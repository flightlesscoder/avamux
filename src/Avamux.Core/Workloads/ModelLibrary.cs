using System.Text;
using System.Text.RegularExpressions;
using Avamux.Core.Logging;

namespace Avamux.Core.Workloads;

/// <summary>A model on disk. A model split into shards is one entry, at its first shard.</summary>
public sealed class ModelFile
{
    public string Path { get; set; } = "";
    /// <summary>The file's name (without the extension and shard numbers).</summary>
    public string Name { get; set; } = "";
    /// <summary>The name in the file's metadata (general.name), when it has a useful one.</summary>
    public string? Title { get; set; }
    /// <summary>gguf, ggml (whisper.cpp), onnx, safetensors.</summary>
    public string Format { get; set; } = "";
    public long Bytes { get; set; }
    public int Shards { get; set; } = 1;
    public DateTime Modified { get; set; }
    public string? Architecture { get; set; }
    /// <summary>"27B", "35B-A3B" (general.size_label).</summary>
    public string? Size { get; set; }
    public string? Quant { get; set; }
    public long? ContextLength { get; set; }
    public long? Layers { get; set; }
    public long? Experts { get; set; }
    /// <summary>Attention's shape, for how much room the context takes (KV cache): key/value heads, and each head's key and value size. Null for models whose layers differ (hybrids).</summary>
    public long? KvHeads { get; set; }
    public long? KeyLength { get; set; }
    public long? ValueLength { get; set; }
    /// <summary>A hybrid's layers that keep the context (the rest are recurrent); null when every layer does.</summary>
    public long? AttentionLayers { get; set; }
    /// <summary>How much of the weights are the experts (0 to 1), for a mixture of experts.</summary>
    public double? ExpertShare { get; set; }
    /// <summary>Layers that look only at a window of the context (Gemma's sliding window), so they keep less of it.</summary>
    public long? SlidingWindow { get; set; }
    /// <summary>What its chat template says: it thinks before answering (&lt;think&gt;, enable_thinking), it can be handed tools.</summary>
    public bool Thinking { get; set; }
    public bool Tools { get; set; }
    /// <summary>A vision/audio projector (mmproj) rather than a model on its own.</summary>
    public bool Projector { get; set; }
    public string? Error { get; set; }
    /// <summary>What it is (see <see cref="ModelKinds"/>): chat, projector, image, video, vae, text-encoder, lora …</summary>
    public string? Kind { get; set; }
    /// <summary>Its family: an architecture for chat models (qwen3, gemma3 …), sdxl, flux, wan, whisper … for the rest.</summary>
    public string? Family { get; set; }
    /// <summary>For a projector: what it lets its model take in (vision, audio, vision+audio).</summary>
    public string? Projects { get; set; }
    /// <summary>The diffusers pipeline folder it is a part of, when it is one.</summary>
    public string? Pipeline { get; set; }
    /// <summary>See <see cref="ModelKinds.PartialHash"/>; worked out only for files that might be copies of one another.</summary>
    public string? PartialHash { get; set; }
    /// <summary>How it was read; entries read by an older avamux are read again.</summary>
    public int Version { get; set; }
    public const int CurrentVersion = 6;

    /// <summary>For a model: the projectors beside it (its mmproj files). For a projector: the models it goes with.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public List<string> PairedWith { get; set; } = [];
    /// <summary>Other files that are the same file (same size and fingerprint), when <see cref="ModelLibrary.FindDuplicates"/> looked.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public List<string> SameAs { get; set; } = [];

    internal ModelFile Copy() => (ModelFile)MemberwiseClone();
}

/// <summary>
/// The model files under a few folders: GGUF ones with what their header says (architecture, size, quantisation,
/// context, layers), whisper.cpp's ggml files, ONNX and safetensors files by name and size. Reading a header takes a
/// few milliseconds, but there can be hundreds of files, so results are kept by path, size and time.
/// </summary>
public sealed partial class ModelLibrary(string cacheFile)
{
    private readonly object _gate = new();
    private Dictionary<string, ModelFile>? _cache;

    public static IEnumerable<string> DefaultFolders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            System.IO.Path.Combine(home, "models"), System.IO.Path.Combine(home, ".ollama", "models"), System.IO.Path.Combine(home, ".lmstudio", "models"),
            System.IO.Path.Combine(home, ".cache", "huggingface", "hub"), System.IO.Path.Combine(home, ".cache", "lm-studio", "models"),
            System.IO.Path.Combine(home, ".cache", "llama.cpp"),
        ];
        return candidates.Where(Directory.Exists);
    }

    [GeneratedRegex(@"-(\d{5})-of-(\d{5})\.(gguf|safetensors)$", RegexOptions.IgnoreCase)]
    private static partial Regex Shard();

    private static readonly string[] Extensions = [".gguf", ".onnx", ".safetensors", ".bin", ".ckpt"];

    /// <summary>Scans the folders (recursively, following no links into themselves) and returns the models, biggest first.</summary>
    public List<ModelFile> Scan(IEnumerable<string> folders, CancellationToken ct = default)
    {
        LoadCache();
        var found = new Dictionary<string, ModelFile>();
        var shards = new Dictionary<string, List<(FileInfo Info, string SeenAs)>>();
        var seen = new HashSet<string>();
        foreach (var root in folders.Select(Ai.AiService.ExpandHome).Where(Directory.Exists))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System, MaxRecursionDepth = 8 };
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*", options); } catch { continue; }
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
                if (!Extensions.Contains(ext)) continue;
                FileInfo info;
                try { info = new FileInfo(WorkloadService.RealPath(path)); } catch { continue; }
                if (!info.Exists || !seen.Add(info.FullName)) continue;
                if (info.Length < 1_000_000) continue; // configs, tokenizers, tiny test files
                if (ext == ".bin" && !System.IO.Path.GetFileName(path).StartsWith("ggml-", StringComparison.OrdinalIgnoreCase)) continue;
                if (ext is ".gguf" or ".safetensors" && Shard().Match(System.IO.Path.GetFileName(path)) is { Success: true } sm)
                {
                    var key = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, System.IO.Path.GetFileName(path)[..sm.Index]);
                    if (!shards.TryGetValue(key, out var list)) shards[key] = list = [];
                    list.Add((info, path));
                    continue;
                }
                found[info.FullName] = Describe(info, path);
            }
        }
        foreach (var (_, parts) in shards)
        {
            var (first, seenAs) = parts.OrderBy(p => System.IO.Path.GetFileName(p.SeenAs), StringComparer.Ordinal).First();
            // A copy: the cache keeps what the first shard's own header and size say, so the next scan finds it there.
            var m = Describe(first, seenAs).Copy();
            m.Name = Shard().Replace(System.IO.Path.GetFileName(seenAs), "");
            m.PairedWith = [];
            m.Bytes = parts.Sum(p => p.Info.Length);
            m.Shards = parts.Count;
            found[first.FullName] = m;
        }
        SaveCache();
        var models = found.Values.OrderByDescending(m => m.Bytes).ToList();
        Pair(models);
        return models;
    }

    /// <summary>
    /// Each projector with the models beside it (in the same folder; when there are several, the one whose name is
    /// most like the projector's first), and each model with its projectors.
    /// </summary>
    internal static void Pair(List<ModelFile> models)
    {
        foreach (var m in models) m.PairedWith = [];
        var byDir = models.GroupBy(m => System.IO.Path.GetDirectoryName(m.Path) ?? "");
        foreach (var dir in byDir)
        {
            var projectors = dir.Where(m => m.Projector).ToList();
            var chats = dir.Where(m => !m.Projector && m.Kind is ModelKinds.Chat or null && m.Format == "gguf").ToList();
            if (projectors.Count == 0 || chats.Count == 0) continue;
            foreach (var p in projectors)
            {
                var stem = Stem(p.Name.Replace("mmproj", "", StringComparison.OrdinalIgnoreCase));
                var best = chats.OrderByDescending(c => Common(Stem(c.Name), stem)).ToList();
                // With one model in the folder it is the one; with several, those that share the most of the name.
                var top = Common(Stem(best[0].Name), stem);
                foreach (var c in best.Where(c => chats.Count == 1 || Common(Stem(c.Name), stem) == top && top >= 4))
                {
                    c.PairedWith.Add(p.Path);
                    p.PairedWith.Add(c.Path);
                }
            }
        }
    }

    private static string Stem(string name) =>
        Regex.Replace(name.ToLowerInvariant(), @"[-_.](i?q\d[\w]*|f16|bf16|f32|ud|gguf)\b", "").Trim('-', '_', '.');

    private static int Common(string a, string b)
    {
        var n = 0;
        while (n < a.Length && n < b.Length && a[n] == b[n]) n++;
        return n;
    }

    /// <summary>
    /// Files that are the same file in more than one place: the same size, then the same fingerprint (see
    /// <see cref="ModelKinds.PartialHash"/>, kept with the file's entry). Sets <see cref="ModelFile.SameAs"/>; returns the groups.
    /// </summary>
    public List<List<ModelFile>> FindDuplicates(IReadOnlyList<ModelFile> models, CancellationToken ct = default)
    {
        LoadCache();
        var groups = new List<List<ModelFile>>();
        foreach (var bySize in models.Where(m => m.Bytes >= 16_000_000).GroupBy(m => m.Bytes).Where(g => g.Count() > 1))
        {
            foreach (var m in bySize)
            {
                ct.ThrowIfCancellationRequested();
                if (m.PartialHash is not null) continue;
                try { m.PartialHash = ModelKinds.PartialHash(m.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                lock (_gate) if (_cache!.TryGetValue(m.Path, out var cached)) cached.PartialHash = m.PartialHash;
            }
            foreach (var same in bySize.Where(m => m.PartialHash is not null).GroupBy(m => m.PartialHash).Where(g => g.Count() > 1))
            {
                var list = same.ToList();
                foreach (var m in list) m.SameAs = list.Where(o => o != m).Select(o => o.Path).ToList();
                groups.Add(list);
            }
        }
        SaveCache();
        return groups;
    }

    /// <summary>
    /// One file, as a scan would describe it (from the cache when unchanged): a profile's model. A shard stands for its
    /// whole set. Null when there is no such file.
    /// </summary>
    public ModelFile? Info(string path)
    {
        path = Ai.AiService.ExpandHome(path);
        FileInfo info;
        try { info = new FileInfo(WorkloadService.RealPath(path)); } catch { return null; }
        if (!info.Exists) return null;
        LoadCache();
        ModelFile m;
        lock (_gate) m = _cache!.TryGetValue(info.FullName, out var c) && c.Bytes == info.Length && c.Modified == info.LastWriteTimeUtc && c.Version == ModelFile.CurrentVersion ? c : null!;
        var fresh = m is null;
        m ??= Describe(info, path);
        if (fresh) SaveCache();
        if (Shard().Match(System.IO.Path.GetFileName(path)) is { Success: true } sm)
        {
            var stem = System.IO.Path.GetFileName(path)[..sm.Index];
            var parts = Directory.EnumerateFiles(System.IO.Path.GetDirectoryName(info.FullName)!, stem + "-*-of-*" + System.IO.Path.GetExtension(path)).ToList();
            m = m.Copy();
            m.Name = stem;
            m.Bytes = parts.Sum(f => new FileInfo(f).Length);
            m.Shards = parts.Count;
        }
        return m;
    }

    /// <param name="seenAs">The path it was found at: a link's own name (a Hugging Face snapshot's) says what the file is; the file it points at is named by its hash.</param>
    private ModelFile Describe(FileInfo info, string seenAs)
    {
        lock (_gate)
            if (_cache!.TryGetValue(info.FullName, out var cached) && cached.Bytes == info.Length && cached.Modified == info.LastWriteTimeUtc && cached.Version == ModelFile.CurrentVersion)
                return cached;
        var ext = System.IO.Path.GetExtension(seenAs).ToLowerInvariant();
        var m = new ModelFile
        {
            Path = info.FullName, Name = System.IO.Path.GetFileNameWithoutExtension(seenAs), Bytes = info.Length, Modified = info.LastWriteTimeUtc,
            Format = ext switch { ".gguf" => "gguf", ".bin" => "ggml", _ => ext.TrimStart('.') },
        };
        m.Version = ModelFile.CurrentVersion;
        // The folders it sits in say a lot (…/tts/chatterbox/, …/ltx-video/transformer/), when the file is only "model".
        var parts = seenAs.Split(System.IO.Path.DirectorySeparatorChar);
        var hint = string.Join('/', parts.Skip(Math.Max(0, parts.Length - 4))).ToLowerInvariant();
        try
        {
            switch (ext)
            {
                case ".gguf": Gguf.Fill(info.FullName, m); break;
                case ".safetensors" or ".ckpt":
                    if (ModelKinds.Diffusers(seenAs) is { } pipeline)
                    {
                        (m.Kind, m.Family) = ModelKinds.FromDiffusers(pipeline.Pipeline, pipeline.Part);
                        m.Pipeline = pipeline.Folder;
                    }
                    else if (ext == ".safetensors") (m.Kind, m.Family) = ModelKinds.FromSafetensors(info.FullName, hint);
                    else (m.Kind, m.Family, _) = ModelKinds.FromName(hint);
                    break;
                case ".bin": (m.Kind, m.Family) = (ModelKinds.Transcription, "whisper"); break;
                default:
                    (m.Kind, m.Family, _) = ModelKinds.FromName(hint);
                    if (File.Exists(info.FullName + ".json") && m.Kind == ModelKinds.Other) (m.Kind, m.Family) = (ModelKinds.Speech, "piper");
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or System.Text.Json.JsonException or UnauthorizedAccessException or OverflowException)
        {
            m.Error = ex.Message;
            (m.Kind, m.Family, m.Projects) = ModelKinds.FromName(hint);
        }
        if (m.Name.Contains("mmproj", StringComparison.OrdinalIgnoreCase)) m.Projector = true;
        if (m.Projector) { m.Kind = ModelKinds.Projector; m.Projects ??= "vision"; }
        lock (_gate) _cache![info.FullName] = m;
        return m;
    }

    private void LoadCache()
    {
        lock (_gate)
        {
            if (_cache is not null) return;
            try { _cache = File.Exists(cacheFile) ? JsonUtil.LoadFile<Dictionary<string, ModelFile>>(cacheFile) : []; }
            catch { _cache = []; }
        }
    }

    /// <summary>
    /// Saves every file's entry: Describe put each one there, and what was found in folders not scanned this time is
    /// kept, so scanning one folder does not forget the rest. A sharded model's entry is its first shard alone (its
    /// own size, which the next scan compares), never the model's total.
    /// </summary>
    private void SaveCache()
    {
        try
        {
            lock (_gate) JsonUtil.SaveFile(cacheFile, _cache);
        }
        catch (Exception ex) { Log.Warn("workloads", "Could not save the model cache: " + ex.Message); }
    }
}

/// <summary>Reads the metadata of a GGUF file's header (not its tensors).</summary>
public static class Gguf
{
    private static readonly Dictionary<long, string> FileTypes = new()
    {
        [0] = "F32", [1] = "F16", [2] = "Q4_0", [3] = "Q4_1", [7] = "Q8_0", [8] = "Q5_0", [9] = "Q5_1", [10] = "Q2_K", [11] = "Q3_K_S", [12] = "Q3_K_M",
        [13] = "Q3_K_L", [14] = "Q4_K_S", [15] = "Q4_K_M", [16] = "Q5_K_S", [17] = "Q5_K_M", [18] = "Q6_K", [19] = "IQ2_XXS", [20] = "IQ2_XS", [21] = "Q2_K_S",
        [22] = "IQ3_XS", [23] = "IQ3_XXS", [24] = "IQ1_S", [25] = "IQ4_NL", [26] = "IQ3_S", [27] = "IQ3_M", [28] = "IQ2_S", [29] = "IQ2_M", [30] = "IQ4_XS",
        [31] = "IQ1_M", [32] = "BF16", [36] = "TQ1_0", [37] = "TQ2_0", [38] = "MXFP4",
    };

    public static Dictionary<string, object> ReadMetadata(string path, int maxKeys = 4096) => Read(path, maxKeys, 0).Meta;

    /// <summary>The metadata, and the names of the first <paramref name="tensorNames"/> tensors (what kind of model it is, when the metadata does not say).</summary>
    public static (Dictionary<string, object> Meta, List<string> Tensors) Read(string path, int maxKeys, int tensorNames)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        using var r = new BinaryReader(f, Encoding.UTF8);
        if (r.ReadUInt32() != 0x46554747) throw new InvalidDataException("not a GGUF file");
        var version = r.ReadUInt32();
        if (version < 2) throw new InvalidDataException($"GGUF version {version} is too old to read");
        var tensorCount = r.ReadUInt64();
        var count = r.ReadUInt64();
        var meta = new Dictionary<string, object>();
        var names = new List<string>();
        for (ulong i = 0; i < count; i++)
        {
            if (i >= (ulong)maxKeys && tensorNames == 0) break;
            var key = Str(r);
            var type = r.ReadUInt32();
            var value = Value(r, type, keep: !key.StartsWith("tokenizer.", StringComparison.Ordinal));
            if (value is not null && i < (ulong)maxKeys) meta[key] = value;
        }
        for (ulong i = 0; i < tensorCount && names.Count < tensorNames; i++)
        {
            names.Add(Str(r));
            var dims = r.ReadUInt32();
            if (dims > 8) throw new InvalidDataException("bad tensor dimensions");
            r.BaseStream.Seek(dims * 8L + 4 + 8, SeekOrigin.Current); // the dimensions, the type, the offset
        }
        return (meta, names);
    }

    /// <summary>
    /// How much of a file's weights its experts are (tensors named *_exps), from where each tensor starts: what stays in
    /// RAM when a server keeps the experts off the card. Null when it has none, or the file cannot be read.
    /// </summary>
    public static double? ExpertShare(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            using var r = new BinaryReader(f, Encoding.UTF8);
            if (r.ReadUInt32() != 0x46554747) return null;
            r.ReadUInt32();
            var tensorCount = r.ReadUInt64();
            var count = r.ReadUInt64();
            long alignment = 32;
            for (ulong i = 0; i < count; i++)
            {
                var key = Str(r);
                var v = Value(r, r.ReadUInt32(), keep: key == "general.alignment");
                if (key == "general.alignment" && v is long a && a > 0) alignment = a;
            }
            var tensors = new List<(bool Expert, ulong Offset)>();
            for (ulong i = 0; i < tensorCount; i++)
            {
                var name = Str(r);
                var dims = r.ReadUInt32();
                if (dims > 8) return null;
                r.BaseStream.Seek(dims * 8L + 4, SeekOrigin.Current);
                tensors.Add((name.Contains("_exps", StringComparison.Ordinal), r.ReadUInt64()));
            }
            if (!tensors.Any(t => t.Expert)) return null;
            var data = (r.BaseStream.Position + alignment - 1) / alignment * alignment;
            var end = (ulong)(f.Length - data);
            var sorted = tensors.OrderBy(t => t.Offset).ToList();
            double experts = 0, all = 0;
            for (var i = 0; i < sorted.Count; i++)
            {
                var size = (i + 1 < sorted.Count ? sorted[i + 1].Offset : end) - sorted[i].Offset;
                all += size;
                if (sorted[i].Expert) experts += size;
            }
            return all > 0 ? experts / all : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or UnauthorizedAccessException) { return null; }
    }

    public static void Fill(string path, ModelFile m)
    {
        var (meta, tensors) = Read(path, 4096, 64);
        (m.Kind, m.Family, m.Projects) = ModelKinds.FromGguf(meta, tensors, m.Name);
        string? S(string k) => meta.TryGetValue(k, out var v) ? v as string : null;
        long? L(string k) => meta.TryGetValue(k, out var v) ? v switch { long l => l, int i => i, uint u => u, ulong ul => (long)ul, _ => null } : null;
        var arch = S("general.architecture");
        m.Architecture = arch;
        if (S("general.name") is { Length: > 0 } name && !System.Text.RegularExpressions.Regex.IsMatch(name, "^[0-9a-f]{16,}$")) m.Title = name;
        m.Size = S("general.size_label");
        if (L("general.file_type") is { } ft) m.Quant = FileTypes.GetValueOrDefault(ft, $"type {ft}");
        if (arch is not null)
        {
            m.ContextLength = L($"{arch}.context_length");
            m.Layers = L($"{arch}.block_count");
            m.Experts = L($"{arch}.expert_count");
            // An array: each layer has its own (a hybrid's attention layers are a few of them); left unknown.
            var perLayer = meta.TryGetValue($"{arch}.attention.head_count_kv", out var kv) && kv is string or long[];
            m.KvHeads = perLayer ? null : L($"{arch}.attention.head_count_kv") ?? L($"{arch}.attention.head_count");
            var embed = L($"{arch}.embedding_length");
            var heads = L($"{arch}.attention.head_count");
            m.KeyLength = L($"{arch}.attention.key_length") ?? (embed is > 0 && heads is > 0 ? embed / heads : null);
            m.ValueLength = L($"{arch}.attention.value_length") ?? m.KeyLength;
            m.SlidingWindow = L($"{arch}.attention.sliding_window");
            // Hybrids (attention in some layers, a recurrent kind in the rest): only those layers keep the context.
            if (meta.TryGetValue($"{arch}.attention.head_count_kv", out var perLayerKv) && perLayerKv is long[] kvs && kvs.Length > 0)
            {
                m.KvHeads = kvs.Max();
                m.AttentionLayers = kvs.Count(k => k > 0);
            }
            else if (L($"{arch}.full_attention_interval") is > 0 and var interval && m.Layers is > 0)
                m.AttentionLayers = m.Layers / interval;
            if (m.Experts is > 1) m.ExpertShare = ExpertShare(path);
        }
        if (S("tokenizer.chat_template") is { Length: > 0 } template)
        {
            m.Thinking = template.Contains("<think>", StringComparison.Ordinal) || template.Contains("enable_thinking", StringComparison.Ordinal)
                || template.Contains("reasoning_content", StringComparison.Ordinal) || template.Contains("<|channel|>", StringComparison.Ordinal);
            m.Tools = template.Contains("tools", StringComparison.Ordinal) || template.Contains("tool_call", StringComparison.Ordinal);
        }
        if (m.Kind == ModelKinds.Projector || S("general.type") is "mmproj" or "projector") { m.Projector = true; m.Kind = ModelKinds.Projector; }
    }

    private static string Str(BinaryReader r)
    {
        var len = r.ReadUInt64();
        if (len > 1 << 20) throw new InvalidDataException("bad string length");
        return Encoding.UTF8.GetString(r.ReadBytes((int)len));
    }

    private static int Size(uint type) => type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => -1 };

    private static object? Value(BinaryReader r, uint type, bool keep)
    {
        switch (type)
        {
            case 0: return (long)r.ReadByte();
            case 1: return (long)r.ReadSByte();
            case 2: return (long)r.ReadUInt16();
            case 3: return (long)r.ReadInt16();
            case 4: return (long)r.ReadUInt32();
            case 5: return (long)r.ReadInt32();
            case 6: return (double)r.ReadSingle();
            case 7: return r.ReadByte() != 0;
            case 8: return Str(r);
            case 10: return (long)r.ReadUInt64();
            case 11: return r.ReadInt64();
            case 12: return r.ReadDouble();
            case 9:
            {
                var itemType = r.ReadUInt32();
                var n = r.ReadUInt64();
                var size = Size(itemType);
                // Small arrays of whole numbers are kept (a hybrid's key/value heads, layer by layer).
                if (keep && n <= 1024 && itemType is 0 or 1 or 2 or 3 or 4 or 5 or 10 or 11)
                {
                    var items = new long[n];
                    for (ulong i = 0; i < n; i++) items[i] = (long)Value(r, itemType, false)!;
                    return items;
                }
                if (size > 0) { r.BaseStream.Seek((long)n * size, SeekOrigin.Current); return keep ? $"[{n} items]" : null; }
                for (ulong i = 0; i < n; i++) Value(r, itemType, false);
                return keep ? $"[{n} items]" : null;
            }
            default: throw new InvalidDataException($"unknown GGUF value type {type}");
        }
    }
}
