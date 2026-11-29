using System.Runtime.InteropServices;
using SkiaSharp;

namespace Avamux.Core.Media;

/// <summary>A mask: one byte a pixel, 255 where a picture is to change, 0 where it stays.</summary>
public sealed class Mask
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Data { get; }

    public Mask(int width, int height, byte[]? data = null)
    {
        if (width <= 0 || height <= 0) throw new ArgumentException("A mask needs a size.");
        Width = width; Height = height;
        Data = data ?? new byte[width * height];
        if (Data.Length != width * height) throw new ArgumentException("The mask's data is not its size.");
    }

    public byte this[int x, int y] { get => Data[y * Width + x]; set => Data[y * Width + x] = value; }

    public Mask Clone() => new(Width, Height, (byte[])Data.Clone());

    /// <summary>How much of the picture it covers, 0 to 1.</summary>
    public double Coverage => Data.Count(b => b >= 128) / (double)Data.Length;

    public bool IsEmpty => !Data.Any(b => b >= 128);

    /// <summary>The smallest rectangle holding all of it; null when it is empty.</summary>
    public SKRectI? Bounds()
    {
        int x0 = Width, y0 = Height, x1 = -1, y1 = -1;
        for (var y = 0; y < Height; y++)
        {
            var row = y * Width;
            for (var x = 0; x < Width; x++)
                if (Data[row + x] >= 128) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; y1 = y; }
        }
        return x1 < 0 ? null : new SKRectI(x0, y0, x1 + 1, y1 + 1);
    }

    /// <summary>Everything at or over half is in, the rest out.</summary>
    public Mask Threshold()
    {
        var m = Clone();
        for (var i = 0; i < m.Data.Length; i++) m.Data[i] = m.Data[i] >= 128 ? (byte)255 : (byte)0;
        return m;
    }

    public Mask Invert()
    {
        var m = Clone();
        for (var i = 0; i < m.Data.Length; i++) m.Data[i] = (byte)(255 - m.Data[i]);
        return m;
    }

    public Mask Union(Mask other)
    {
        if (other.Width != Width || other.Height != Height) other = other.Resize(Width, Height);
        var m = Clone();
        for (var i = 0; i < m.Data.Length; i++) m.Data[i] = Math.Max(m.Data[i], other.Data[i]);
        return m;
    }

    /// <summary>Grows it by <paramref name="pixels"/> all round (shrinks it when negative), nearly round at the corners.</summary>
    public Mask Grow(int pixels)
    {
        if (pixels == 0) return Threshold();
        var inside = pixels > 0;
        // The distance (3 straight, 4 diagonal: a chamfer close to round) from each pixel to the nearest one of the other kind.
        var d = Distances(inside ? b => b >= 128 : b => b < 128);
        var limit = Math.Abs(pixels) * 3;
        var m = new Mask(Width, Height);
        for (var i = 0; i < d.Length; i++)
        {
            var set = Data[i] >= 128;
            m.Data[i] = inside ? (set || d[i] <= limit ? (byte)255 : (byte)0) : (set && d[i] > limit ? (byte)255 : (byte)0);
        }
        return m;
    }

    private int[] Distances(Func<byte, bool> from)
    {
        const int Far = int.MaxValue / 4;
        var d = new int[Data.Length];
        for (var i = 0; i < d.Length; i++) d[i] = from(Data[i]) ? 0 : Far;
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var i = y * Width + x;
                var v = d[i];
                if (x > 0) v = Math.Min(v, d[i - 1] + 3);
                if (y > 0)
                {
                    v = Math.Min(v, d[i - Width] + 3);
                    if (x > 0) v = Math.Min(v, d[i - Width - 1] + 4);
                    if (x < Width - 1) v = Math.Min(v, d[i - Width + 1] + 4);
                }
                d[i] = v;
            }
        for (var y = Height - 1; y >= 0; y--)
            for (var x = Width - 1; x >= 0; x--)
            {
                var i = y * Width + x;
                var v = d[i];
                if (x < Width - 1) v = Math.Min(v, d[i + 1] + 3);
                if (y < Height - 1)
                {
                    v = Math.Min(v, d[i + Width] + 3);
                    if (x < Width - 1) v = Math.Min(v, d[i + Width + 1] + 4);
                    if (x > 0) v = Math.Min(v, d[i + Width - 1] + 4);
                }
                d[i] = v;
            }
        return d;
    }

    /// <summary>Soft edges: blurred over about <paramref name="pixels"/> (three box blurs, close to a Gaussian).</summary>
    public Mask Feather(int pixels)
    {
        if (pixels <= 0) return Clone();
        var r = Math.Max(1, pixels / 3);
        var a = Data.Select(b => (float)b).ToArray();
        var tmp = new float[a.Length];
        for (var pass = 0; pass < 3; pass++)
        {
            BoxBlur(a, tmp, Width, Height, r, horizontal: true);
            BoxBlur(tmp, a, Width, Height, r, horizontal: false);
        }
        return new Mask(Width, Height, a.Select(v => (byte)Math.Clamp((int)MathF.Round(v), 0, 255)).ToArray());
    }

    private static void BoxBlur(float[] src, float[] dst, int w, int h, int r, bool horizontal)
    {
        var lines = horizontal ? h : w;
        var length = horizontal ? w : h;
        for (var line = 0; line < lines; line++)
        {
            int At(int i) => horizontal ? line * w + Math.Clamp(i, 0, length - 1) : Math.Clamp(i, 0, length - 1) * w + line;
            float sum = 0;
            for (var i = -r; i <= r; i++) sum += src[At(i)];
            for (var i = 0; i < length; i++)
            {
                dst[horizontal ? line * w + i : i * w + line] = sum / (2 * r + 1);
                sum += src[At(i + r + 1)] - src[At(i - r)];
            }
        }
    }

    public Mask Crop(SKRectI rect)
    {
        var m = new Mask(rect.Width, rect.Height);
        for (var y = 0; y < rect.Height; y++)
        {
            var sy = y + rect.Top;
            if (sy < 0 || sy >= Height) continue;
            for (var x = 0; x < rect.Width; x++)
            {
                var sx = x + rect.Left;
                if (sx >= 0 && sx < Width) m.Data[y * rect.Width + x] = Data[sy * Width + sx];
            }
        }
        return m;
    }

    /// <summary>Scaled (bilinear) to another size.</summary>
    public Mask Resize(int width, int height)
    {
        if (width == Width && height == Height) return Clone();
        var m = new Mask(width, height);
        for (var y = 0; y < height; y++)
        {
            var fy = Math.Clamp((y + 0.5) * Height / height - 0.5, 0, Height - 1);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, Height - 1);
            var ty = fy - y0;
            for (var x = 0; x < width; x++)
            {
                var fx = Math.Clamp((x + 0.5) * Width / width - 0.5, 0, Width - 1);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, Width - 1);
                var tx = fx - x0;
                var top = this[x0, y0] * (1 - tx) + this[x1, y0] * tx;
                var bottom = this[x0, y1] * (1 - tx) + this[x1, y1] * tx;
                m.Data[y * width + x] = (byte)Math.Clamp((int)Math.Round(top * (1 - ty) + bottom * ty), 0, 255);
            }
        }
        return m;
    }

    /// <summary>The same mask on a bigger canvas: <paramref name="left"/> and <paramref name="top"/> pixels in, the rest empty.</summary>
    public Mask Pad(int left, int top, int right, int bottom)
    {
        var m = new Mask(Width + left + right, Height + top + bottom);
        for (var y = 0; y < Height; y++) Array.Copy(Data, y * Width, m.Data, (y + top) * m.Width + left, Width);
        return m;
    }

    /// <summary>Fills a rectangle (or the oval in it) in.</summary>
    public void Fill(SKRectI rect, bool oval = false)
    {
        var r = SKRectI.Intersect(rect, new SKRectI(0, 0, Width, Height));
        double cx = rect.MidX, cy = rect.MidY, rx = Math.Max(1, rect.Width / 2.0), ry = Math.Max(1, rect.Height / 2.0);
        for (var y = r.Top; y < r.Bottom; y++)
            for (var x = r.Left; x < r.Right; x++)
            {
                if (oval)
                {
                    double dx = (x + 0.5 - cx) / rx, dy = (y + 0.5 - cy) / ry;
                    if (dx * dx + dy * dy > 1) continue;
                }
                Data[y * Width + x] = 255;
            }
    }

    /// <summary>A mask from a picture: its brightness where it is opaque (white = change), at the size given.</summary>
    public static Mask FromImage(SKBitmap picture, int width, int height)
    {
        var px = ImageOps.Pixels(picture);
        var m = new Mask(picture.Width, picture.Height);
        for (var i = 0; i < m.Data.Length; i++)
        {
            int r = px[i * 4], g = px[i * 4 + 1], b = px[i * 4 + 2], a = px[i * 4 + 3];
            // Premultiplied: the colour is already scaled by its alpha.
            m.Data[i] = (byte)Math.Clamp((r * 299 + g * 587 + b * 114) / 1000, 0, 255);
            if (a == 0) m.Data[i] = 0;
        }
        return m.Resize(width, height);
    }

    public static Mask Load(string path, int width, int height)
    {
        using var bitmap = ImageOps.Load(path);
        return FromImage(bitmap, width, height);
    }

    /// <summary>Where a picture is see-through (a PNG with parts erased): those parts, as a mask.</summary>
    public static Mask? FromTransparency(SKBitmap picture)
    {
        if (picture.AlphaType == SKAlphaType.Opaque) return null;
        var px = ImageOps.Pixels(picture);
        var m = new Mask(picture.Width, picture.Height);
        var any = 0;
        for (var i = 0; i < m.Data.Length; i++)
            if (px[i * 4 + 3] < 128) { m.Data[i] = 255; any++; }
        // A few see-through pixels (an antialiased edge) are not a mask.
        return any > m.Data.Length / 500 ? m : null;
    }

    public byte[] ToPng()
    {
        var info = new SKImageInfo(Width, Height, SKColorType.Gray8, SKAlphaType.Opaque);
        using var bitmap = new SKBitmap(info);
        var rowBytes = bitmap.RowBytes;
        var buffer = new byte[rowBytes * Height];
        for (var y = 0; y < Height; y++) Array.Copy(Data, y * Width, buffer, y * rowBytes, Width);
        Marshal.Copy(buffer, 0, bitmap.GetPixels(), buffer.Length);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public void Save(string path) => File.WriteAllBytes(path, ToPng());
}

/// <summary>The picture work an edit needs, done here rather than by the model: loading upright, padding, scaling, putting back.</summary>
public static class ImageOps
{
    public static readonly SKImageInfo Rgba = new(1, 1, SKColorType.Rgba8888, SKAlphaType.Premul);

    /// <summary>A picture file (PNG, JPEG, WebP …), turned upright as its camera said, as RGBA.</summary>
    public static SKBitmap Load(string path)
    {
        using var codec = SKCodec.Create(path) ?? throw new InvalidOperationException($"{Path.GetFileName(path)} is not a picture avamux can read.");
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) { bitmap.Dispose(); throw new InvalidOperationException($"{Path.GetFileName(path)} could not be read ({result})."); }
        var upright = Orient(bitmap, codec.EncodedOrigin);
        if (!ReferenceEquals(upright, bitmap)) bitmap.Dispose();
        return upright;
    }

    public static SKBitmap Decode(byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"avamux-pic-{Guid.NewGuid():N}");
        File.WriteAllBytes(path, bytes);
        try { return Load(path); } finally { File.Delete(path); }
    }

    /// <summary>A picture as its camera meant it (EXIF orientation applied).</summary>
    public static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or 0) return source;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        int w = swap ? source.Height : source.Width, h = swap ? source.Width : source.Height;
        var result = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, source.AlphaType));
        using var canvas = new SKCanvas(result);
        // Each maps the stored picture onto the upright one.
        var m = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, w, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, w, -1, 0, h, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, h, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        canvas.SetMatrix(m);
        canvas.DrawBitmap(source, 0, 0);
        return result;
    }

    /// <summary>Its pixels, RGBA (premultiplied), row after row.</summary>
    public static byte[] Pixels(SKBitmap bitmap)
    {
        var b = bitmap.ColorType == SKColorType.Rgba8888 ? bitmap : bitmap.Copy(SKColorType.Rgba8888);
        try
        {
            var bytes = new byte[b.Width * b.Height * 4];
            var rowBytes = b.RowBytes;
            if (rowBytes == b.Width * 4) Marshal.Copy(b.GetPixels(), bytes, 0, bytes.Length);
            else
            {
                var row = new byte[rowBytes];
                for (var y = 0; y < b.Height; y++) { Marshal.Copy(b.GetPixels() + y * rowBytes, row, 0, rowBytes); Array.Copy(row, 0, bytes, y * b.Width * 4, b.Width * 4); }
            }
            return bytes;
        }
        finally { if (!ReferenceEquals(b, bitmap)) b.Dispose(); }
    }

    public static SKBitmap FromPixels(int width, int height, byte[] rgba, SKAlphaType alpha = SKAlphaType.Premul)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, alpha));
        if (bitmap.RowBytes == width * 4) Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
        else for (var y = 0; y < height; y++) Marshal.Copy(rgba, y * width * 4, bitmap.GetPixels() + y * bitmap.RowBytes, width * 4);
        return bitmap;
    }

    /// <summary>On white where it is see-through, so a model gets a whole picture.</summary>
    public static SKBitmap Flatten(SKBitmap source, SKColor? under = null)
    {
        var result = new SKBitmap(new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(result);
        canvas.Clear(under ?? SKColors.White);
        canvas.DrawBitmap(source, 0, 0);
        return result;
    }

    public static SKBitmap Resize(SKBitmap source, int width, int height)
    {
        if (source.Width == width && source.Height == height) return source.Copy();
        var down = width < source.Width || height < source.Height;
        var sampling = down ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear) : new SKSamplingOptions(SKCubicResampler.Mitchell);
        return source.Resize(new SKImageInfo(width, height, SKColorType.Rgba8888, source.AlphaType), sampling)
            ?? throw new InvalidOperationException("The picture could not be scaled.");
    }

    public static SKBitmap Crop(SKBitmap source, SKRectI rect)
    {
        var result = new SKBitmap(new SKImageInfo(rect.Width, rect.Height, SKColorType.Rgba8888, source.AlphaType));
        using var canvas = new SKCanvas(result);
        canvas.DrawBitmap(source, new SKRect(rect.Left, rect.Top, rect.Right, rect.Bottom), new SKRect(0, 0, rect.Width, rect.Height));
        return result;
    }

    /// <summary>
    /// A bigger canvas with the picture on it: the new margins filled with its edges stretched out and blurred, so a
    /// model has colours to start from where it paints the rest.
    /// </summary>
    /// <param name="plain">A flat colour for the margins instead (for models told to fill in plain borders).</param>
    public static SKBitmap Pad(SKBitmap source, int left, int top, int right, int bottom, SKColor? plain = null)
    {
        var w = source.Width + left + right;
        var h = source.Height + top + bottom;
        var result = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(result);
        if (plain is { } colour)
        {
            canvas.Clear(colour);
            canvas.DrawBitmap(source, left, top);
            return result;
        }
        using var image = SKImage.FromBitmap(source);
        using var shader = image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear), SKMatrix.CreateTranslation(left, top));
        var sigma = Math.Max(4, Math.Max(Math.Max(left, right), Math.Max(top, bottom)) / 4f);
        using (var paint = new SKPaint { Shader = shader, ImageFilter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp) })
            canvas.DrawRect(new SKRect(0, 0, w, h), paint);
        canvas.DrawBitmap(source, left, top);
        return result;
    }

    /// <summary>
    /// <paramref name="patch"/> (the size of <paramref name="at"/>) laid over <paramref name="canvas"/> through a soft mask (the
    /// canvas's size): where the mask is 0 the canvas is kept exactly.
    /// </summary>
    public static SKBitmap Composite(SKBitmap canvas, SKBitmap patch, SKRectI at, Mask soft)
    {
        var bg = Pixels(canvas);
        using var sized = patch.Width == at.Width && patch.Height == at.Height ? null : Resize(patch, at.Width, at.Height);
        var fg = Pixels(sized ?? patch);
        for (var y = Math.Max(0, at.Top); y < Math.Min(canvas.Height, at.Bottom); y++)
            for (var x = Math.Max(0, at.Left); x < Math.Min(canvas.Width, at.Right); x++)
            {
                var m = soft[x, y];
                if (m == 0) continue;
                var bi = (y * canvas.Width + x) * 4;
                var fi = ((y - at.Top) * at.Width + (x - at.Left)) * 4;
                for (var c = 0; c < 4; c++) bg[bi + c] = (byte)((bg[bi + c] * (255 - m) + fg[fi + c] * m + 127) / 255);
            }
        return FromPixels(canvas.Width, canvas.Height, bg, canvas.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
    }

    public static byte[] Png(SKBitmap bitmap)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static void SavePng(SKBitmap bitmap, string path) => File.WriteAllBytes(path, Png(bitmap));

    /// <summary>
    /// The size to work at: the shape of <paramref name="width"/> × <paramref name="height"/>, about <paramref name="area"/>
    /// pixels, each side a multiple of <paramref name="multiple"/>, within the server's limits.
    /// </summary>
    public static (int Width, int Height) Fit(int width, int height, int area, int multiple = 64, int maxSide = 2048, int minSide = 256)
    {
        var scale = Math.Sqrt(area / (double)(width * height));
        int Side(double v) => Math.Clamp((int)Math.Round(v / multiple) * multiple, Math.Max(multiple, minSide / multiple * multiple), maxSide / multiple * multiple);
        var w = Side(width * scale);
        var h = Side(height * scale);
        return (w, h);
    }
}
