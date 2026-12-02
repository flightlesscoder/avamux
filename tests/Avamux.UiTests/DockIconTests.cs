using System.IO.Compression;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avamux.Plugins.Dock;

namespace Avamux.UiTests;

/// <summary>The Dock page's icons: SVG (and gzipped SVG) from icon themes drawn at the size asked for, PNG scaled.</summary>
public class DockIconTests
{
    private const string Svg = """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16">
          <style>.ColorScheme-Highlight { color: #3daee9; }</style>
          <rect x="0" y="0" width="16" height="8" fill="#ff0000"/>
          <rect x="0" y="8" width="16" height="8" class="ColorScheme-Highlight" fill="currentColor"/>
        </svg>
        """;

    private static (byte R, byte G, byte B, byte A) Pixel(Bitmap bitmap, int x, int y)
    {
        var size = bitmap.PixelSize;
        var stride = size.Width * 4;
        var buffer = Marshal.AllocHGlobal(stride * size.Height);
        try
        {
            bitmap.CopyPixels(new PixelRect(size), buffer, stride * size.Height, stride);
            var bytes = new byte[4];
            Marshal.Copy(buffer + y * stride + x * 4, bytes, 0, 4);
            // Bgra8888 is what Avalonia decodes to here.
            return bitmap.Format == PixelFormat.Rgba8888 ? (bytes[0], bytes[1], bytes[2], bytes[3]) : (bytes[2], bytes[1], bytes[0], bytes[3]);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [AvaloniaFact]
    public async Task Svg_icons_are_drawn_at_the_size_asked_for()
    {
        var dir = Directory.CreateTempSubdirectory("avamux-icons-");
        try
        {
            var svg = Path.Combine(dir.FullName, "two.svg");
            File.WriteAllText(svg, Svg);
            var bitmap = await AppIcons.LoadAsync(svg, 64);
            Assert.NotNull(bitmap);
            Assert.Equal(new PixelSize(64, 64), bitmap!.PixelSize);
            var top = Pixel(bitmap, 32, 10);
            Assert.True(top.R > 200 && top.G < 40 && top.B < 40, $"top {top}");
            var bottom = Pixel(bitmap, 32, 54);
            Assert.True(bottom.A > 200 && bottom.B > 180, $"bottom {bottom}");      // currentColor from the theme's style

            var svgz = Path.Combine(dir.FullName, "two.svgz");
            await using (var gz = new GZipStream(File.Create(svgz), CompressionLevel.Fastest)) await gz.WriteAsync(System.Text.Encoding.UTF8.GetBytes(Svg));
            Assert.Equal(new PixelSize(48, 48), (await AppIcons.LoadAsync(svgz, 48))!.PixelSize);

            Assert.Null(await AppIcons.LoadAsync(Path.Combine(dir.FullName, "missing.svg"), 48));
            File.WriteAllText(Path.Combine(dir.FullName, "empty.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 16 16\"><rect x=\"40\" y=\"40\" width=\"4\" height=\"4\"/></svg>");
            Assert.Null(await AppIcons.LoadAsync(Path.Combine(dir.FullName, "empty.svg"), 48));      // draws nothing: the next icon is tried
            File.WriteAllText(Path.Combine(dir.FullName, "bad.svg"), "not svg");
            Assert.Null(await AppIcons.LoadAsync(Path.Combine(dir.FullName, "bad.svg"), 48));
        }
        finally { dir.Delete(true); }
    }
}
