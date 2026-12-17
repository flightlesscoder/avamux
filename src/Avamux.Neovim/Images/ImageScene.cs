using SkiaSharp;

namespace Avamux.Neovim.Images;

/// <summary>Which protocol an image came by: ids are separate per route.</summary>
public enum ImageRoute { Ext, Kitty }

public readonly record struct ImageKey(ImageRoute Route, long Id);

/// <summary>
/// An image's data and, once decoded off the UI thread, its pixels. Decoding starts as soon as the data arrives;
/// <see cref="Image"/> stays null until it is done (or for good when the data is not a picture Skia can read).
/// </summary>
public sealed class StoredImage
{
    private volatile SKImage? _image;
    private volatile bool _done;

    public StoredImage(byte[] encoded) => Encoded = encoded;

    /// <summary>The bytes as sent (PNG or any format Skia decodes).</summary>
    public byte[] Encoded { get; }
    public SKImage? Image => _image;
    public bool Done => _done;
    public string? Error { get; private set; }
    public int Width => _image?.Width ?? 0;
    public int Height => _image?.Height ?? 0;
    public long DecodedBytes => _image is { } i ? (long)i.Width * i.Height * 4 : 0;
    /// <summary>When the scene got it (a counter): the oldest go first when memory runs short.</summary>
    internal long Arrived { get; set; }
    /// <summary>Milliseconds the decode took.</summary>
    public double DecodeMs { get; private set; }

    /// <summary>Decodes on the thread pool; <paramref name="done"/> runs there when finished (also on failure).</summary>
    public void StartDecode(Action<StoredImage> done)
    {
        Task.Run(() =>
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                using var bitmap = SKBitmap.Decode(Encoded);
                if (bitmap is null) Error = "not an image Skia can decode";
                else
                {
                    bitmap.SetImmutable();
                    _image = SKImage.FromBitmap(bitmap);
                }
            }
            catch (Exception e)
            {
                Error = e.Message;
            }
            DecodeMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _done = true;
            done(this);
        });
    }

    private readonly object _scaleGate = new();
    private (int W, int H, SKImage Image)? _scaled;
    private (int W, int H)? _scaling;

    /// <summary>
    /// The image to draw at <paramref name="w"/>×<paramref name="h"/> device pixels. A picture much larger than that
    /// is scaled once, on the thread pool, and kept: drawing the full picture scaled down in every frame costs tens of
    /// milliseconds. Until the scaled copy is ready this returns null and <paramref name="ready"/> runs (on the
    /// thread pool) when it is.
    /// </summary>
    public SKImage? ImageFor(int w, int h, Action ready)
    {
        var image = _image;
        if (image is null || w <= 0 || h <= 0) return image;
        // Small pictures, or ones not much larger on screen, are cheap to draw as they are.
        var pixels = (long)image.Width * image.Height;
        if (pixels <= 512L * 512 || pixels <= 4L * w * h) return image;
        lock (_scaleGate)
        {
            if (_scaled is { } s && s.W == w && s.H == h) return s.Image;
            if (_scaling == (w, h)) return null;
            _scaling = (w, h);
        }
        Task.Run(() =>
        {
            SKImage? scaled = null;
            try
            {
                using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
                using var pixmap = bitmap.PeekPixels();
                if (image.ScalePixels(pixmap, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)))
                {
                    bitmap.SetImmutable();
                    scaled = SKImage.FromBitmap(bitmap);
                }
            }
            catch { }
            lock (_scaleGate)
            {
                if (_scaling != (w, h)) { scaled?.Dispose(); return; }
                _scaling = null;
                // An old scaled copy may still be in a recorded picture: Skia keeps its own reference.
                _scaled?.Image.Dispose();
                _scaled = scaled is null ? null : (w, h, scaled);
            }
            if (scaled is not null) ready();
        });
        return null;
    }

    /// <summary>Sets pixels decoded elsewhere (raw RGB/RGBA from the kitty route).</summary>
    public void SetDecoded(SKImage image)
    {
        _image = image;
        _done = true;
    }
}

/// <summary>An image drawn over the grid at fixed cells (nvim: a direct placement; kitty: a placement).</summary>
/// <param name="Cols">Width in cells; null = from the image's size (keeping its shape when only one is given).</param>
/// <param name="Source">The part of the image to draw, in image pixels; null = all of it.</param>
/// <param name="OffsetX">Pixels from the left edge of the first cell (kitty's X).</param>
public sealed record DirectPlacement(ImageKey Image, int PlacementId, int Row, int Col, int? Cols, int? Rows, int Z,
    SKRectI? Source = null, int OffsetX = 0, int OffsetY = 0);

/// <summary>A prototype for placeholder cells: the image is fitted into Cols×Rows cells (shape kept, centred) and each placeholder cell draws its tile.</summary>
public sealed record VirtualPlacement(ImageKey Image, int PlacementId, int Cols, int Rows);

/// <summary>
/// The images nvim placed, as of its last <c>flush</c>: changes are queued as they arrive and applied together at the
/// flush, so a frame never shows a half-done change (an image deleted but its replacement not yet placed). Used on
/// the UI thread, except <see cref="ImageReady"/>, raised on the thread pool when a decode finishes.
/// </summary>
public sealed class ImageScene
{
    private readonly Dictionary<ImageKey, StoredImage> _images = new();
    private readonly Dictionary<(ImageKey, int), DirectPlacement> _direct = new();
    private readonly Dictionary<(ImageKey, int), VirtualPlacement> _virtual = new();
    private readonly List<Action> _pending = [];
    private DirectPlacement[] _directSorted = [];

    /// <summary>Raised on the thread pool when an image finished decoding (or failed): placements using it can be drawn.</summary>
    public event Action<ImageKey>? ImageReady;

    /// <summary>Decoded pixels kept at most (images without placements are dropped first); kitty's default quota.</summary>
    public long QuotaBytes { get; set; } = 320L * 1024 * 1024;

    /// <summary>Bumped by every applied change and every finished decode.</summary>
    public long Version { get; private set; }

    public int ImageCount => _images.Count;
    public long EncodedBytes => _images.Values.Sum(i => (long)i.Encoded.Length);
    public long DecodedBytes => _images.Values.Sum(i => i.DecodedBytes);
    public double LastDecodeMs { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Direct placements in drawing order (lowest z first).</summary>
    public IReadOnlyList<DirectPlacement> Direct => _directSorted;
    public bool HasVirtual => _virtual.Count > 0;
    public bool HasPending => _pending.Count > 0;

    public StoredImage? Get(ImageKey key) => _images.GetValueOrDefault(key);

    /// <summary>
    /// The virtual placement and image a placeholder cell refers to: placement id 0 means any placement of the image.
    /// nvim's ext_images ids are looked up before the kitty route's (a cell carries only a number).
    /// </summary>
    public bool TryVirtual(long imageId, int placementId, out VirtualPlacement placement, out StoredImage image) =>
        TryVirtual(imageId, placementId, out placement, out image, out _);

    public bool TryVirtual(long imageId, int placementId, out VirtualPlacement placement, out StoredImage image, out ImageKey key)
    {
        foreach (var route in (ReadOnlySpan<ImageRoute>)[ImageRoute.Ext, ImageRoute.Kitty])
        {
            key = new ImageKey(route, imageId);
            if (!_images.TryGetValue(key, out var img)) continue;
            if (placementId != 0 && _virtual.TryGetValue((key, placementId), out var p)) { placement = p; image = img; return true; }
            foreach (var (k, v) in _virtual)
            {
                if (k.Item1 != key || placementId != 0 && k.Item2 != placementId) continue;
                placement = v; image = img; return true;
            }
        }
        placement = null!; image = null!; key = default;
        return false;
    }

    // ---- changes, queued until Commit ----

    /// <summary>New data for an image (replacing any it had); decoding starts at once.</summary>
    public void PutImage(ImageKey key, StoredImage image)
    {
        if (!image.Done) image.StartDecode(OnDecoded(key));
        _pending.Add(() =>
        {
            image.Arrived = ++_arrivals;
            _images[key] = image;
        });
    }

    private long _arrivals;

    public void PlaceDirect(DirectPlacement p) => _pending.Add(() =>
    {
        _virtual.Remove((p.Image, p.PlacementId));
        _direct[(p.Image, p.PlacementId)] = p;
    });

    public void PlaceVirtual(VirtualPlacement p) => _pending.Add(() =>
    {
        _direct.Remove((p.Image, p.PlacementId));
        _virtual[(p.Image, p.PlacementId)] = p;
    });

    /// <summary>Removes the placements of an image (one placement id, or all with null); keeps its data unless <paramref name="free"/>.</summary>
    public void RemovePlacements(ImageKey key, int? placementId, bool free) => _pending.Add(() =>
    {
        RemoveWhere(_direct, k => k.Item1 == key && (placementId is null || k.Item2 == placementId));
        RemoveWhere(_virtual, k => k.Item1 == key && (placementId is null || k.Item2 == placementId));
        if (free && !_direct.Keys.Any(k => k.Item1 == key) && !_virtual.Keys.Any(k => k.Item1 == key)) _images.Remove(key);
    });

    /// <summary>Removes direct placements matching <paramref name="match"/> (kitty deletes by cell, row, column, z…).</summary>
    public void RemoveDirectWhere(Func<DirectPlacement, bool> match, bool free) => _pending.Add(() =>
    {
        var gone = _direct.Where(kv => match(kv.Value)).Select(kv => kv.Key).ToList();
        foreach (var k in gone) _direct.Remove(k);
        if (free)
            foreach (var key in gone.Select(k => k.Item1).Distinct())
                if (!_direct.Keys.Any(k => k.Item1 == key) && !_virtual.Keys.Any(k => k.Item1 == key)) _images.Remove(key);
    });

    /// <summary>Removes an image with all its placements and data.</summary>
    public void RemoveImage(ImageKey key) => _pending.Add(() =>
    {
        _images.Remove(key);
        RemoveWhere(_direct, k => k.Item1 == key);
        RemoveWhere(_virtual, k => k.Item1 == key);
    });

    /// <summary>Removes every image of a route (kitty's "delete all", or nvim restarting).</summary>
    public void Clear(ImageRoute route, bool free) => _pending.Add(() =>
    {
        RemoveWhere(_direct, k => k.Item1.Route == route);
        if (free)
        {
            RemoveWhere(_virtual, k => k.Item1.Route == route);
            foreach (var k in _images.Keys.Where(k => k.Route == route).ToList()) _images.Remove(k);
        }
    });

    /// <summary>Applies the queued changes (at nvim's flush); true when anything changed.</summary>
    public bool Commit()
    {
        if (_pending.Count == 0) return false;
        foreach (var a in _pending) a();
        _pending.Clear();
        EnforceQuota();
        _directSorted = _direct.Values.OrderBy(p => p.Z).ThenBy(p => p.Image.Id).ToArray();
        Version++;
        return true;
    }

    /// <summary>Drops everything at once (a new nvim).</summary>
    public void Reset()
    {
        _pending.Clear();
        _images.Clear();
        _direct.Clear();
        _virtual.Clear();
        _directSorted = [];
        Version++;
    }

    private Action<StoredImage> OnDecoded(ImageKey key) => img =>
    {
        LastDecodeMs = img.DecodeMs;
        if (img.Error is not null) LastError = $"image {key.Id}: {img.Error}";
        ImageReady?.Invoke(key);
    };

    /// <summary>Raises <see cref="ImageReady"/> (from any thread): a scaled copy of the image became available.</summary>
    public void RaiseReady(ImageKey key) => ImageReady?.Invoke(key);

    /// <summary>Called on the UI thread after <see cref="ImageReady"/>, so the version changes where it is read.</summary>
    public void MarkDecoded() => Version++;

    /// <summary>
    /// Images kept without any placement, at most (oldest dropped first). kitty keeps them until its quota is reached,
    /// and nvim 0.13's vim.ui.img.del leaves them so (d=i): a plugin that swaps images many times a second (pets.nvim)
    /// would otherwise pile them up to <see cref="QuotaBytes"/>.
    /// </summary>
    public long UnplacedQuotaBytes { get; set; } = 32L * 1024 * 1024;

    /// <summary>The memory an image takes: its data as sent and its pixels.</summary>
    private static long Cost(StoredImage i) => i.Encoded.Length + i.DecodedBytes;

    private void EnforceQuota()
    {
        var placed = _direct.Keys.Select(k => k.Item1).Concat(_virtual.Keys.Select(k => k.Item1)).ToHashSet();
        var total = _images.Values.Sum(Cost);
        var unplaced = _images.Where(kv => !placed.Contains(kv.Key)).Sum(kv => Cost(kv.Value));
        if (total <= QuotaBytes && unplaced <= UnplacedQuotaBytes) return;
        // Oldest first, by arrival: a Dictionary's order is not insertion order once entries were removed.
        foreach (var (key, img) in _images.Where(kv => !placed.Contains(kv.Key)).OrderBy(kv => kv.Value.Arrived).ToList())
        {
            if (total <= QuotaBytes && unplaced <= UnplacedQuotaBytes) break;
            var bytes = Cost(img);
            total -= bytes;
            unplaced -= bytes;
            _images.Remove(key);
        }
    }

    private static void RemoveWhere<TV>(Dictionary<(ImageKey, int), TV> d, Func<(ImageKey, int), bool> match)
    {
        foreach (var k in d.Keys.Where(match).ToList()) d.Remove(k);
    }
}
