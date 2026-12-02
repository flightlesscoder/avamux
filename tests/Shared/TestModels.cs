using System.Text;

namespace Avamux.TestSupport;

/// <summary>Model files for tests.</summary>
public static class TestModels
{
    /// <summary>
    /// A GGUF file of a small mixture of experts: 32 layers, 8 key/value heads of 128, a chat template that thinks and
    /// takes tools, and two tensors: attention (100 000 bytes) and the experts (the rest, about 1 MB).
    /// </summary>
    public static void MoeGguf(string path)
    {
        var meta = new List<(string Key, object Value)>
        {
            ("general.architecture", "llama"), ("general.size_label", "8x1B"), ("llama.block_count", 32u), ("llama.attention.head_count", 32u),
            ("llama.attention.head_count_kv", 8u), ("llama.embedding_length", 4096u), ("llama.expert_count", 8u), ("llama.context_length", 131072u),
            ("tokenizer.chat_template", "{% if tools %}…{% endif %}<think>"),
        };
        using var f = File.Create(path);
        using var w = new BinaryWriter(f, Encoding.UTF8);
        void Str(string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ulong)b.Length); w.Write(b); }
        w.Write(0x46554747u); w.Write(3u); w.Write(2ul); w.Write((ulong)meta.Count);
        foreach (var (k, v) in meta)
        {
            Str(k);
            if (v is uint u) { w.Write(4u); w.Write(u); }
            else { w.Write(8u); Str((string)v); }
        }
        foreach (var (name, offset) in new[] { ("blk.0.attn_q.weight", 0ul), ("blk.0.ffn_up_exps.weight", 100_000ul) })
        {
            Str(name); w.Write(1u); w.Write(4ul); w.Write(0u); w.Write(offset);
        }
        w.Flush();
        var data = (f.Position + 31) / 32 * 32;
        w.Write(new byte[data - f.Position]);
        w.Write(new byte[1_100_000]);
    }
}
