using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SkillSync.Daemon.Desktop;

public static class SkillDialIconRenderer
{
    private static readonly int[] StandardIconSizes = [16, 32, 48, 64, 256];

    /// <summary>
    /// Creates a multi-resolution native Windows Icon containing the SkillDial modular-grid mark.
    /// </summary>
    public static Icon CreateAppIcon(int preferredSize = 64)
    {
        try
        {
            using var ms = new MemoryStream();
            WriteMultiResolutionIcoToStream(ms);
            ms.Position = 0;
            return new Icon(ms, new Size(preferredSize, preferredSize));
        }
        catch
        {
            return CreateHubIcon(preferredSize);
        }
    }

    /// <summary>
    /// Renders the SkillDial mark at the requested pixel size and returns a native Windows Icon.
    /// </summary>
    public static Icon CreateHubIcon(int size = 64)
    {
        using var bmp = RenderHubBitmap(size);
        var hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            _ = DestroyIcon(hIcon);
        }
    }

    /// <summary>
    /// Writes a multi-resolution .ico file (16x16, 32x32, 48x48, 64x64, 256x256 PNG-encoded frames)
    /// to disk for embedding in the .exe and for Desktop/Start Menu shortcuts.
    /// </summary>
    public static void SaveIconFile(string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
            WriteMultiResolutionIcoToStream(fs);
        }
        catch
        {
        }
    }

    private static void WriteMultiResolutionIcoToStream(Stream output) => WriteIco(output, StandardIconSizes, RenderHubBitmap);

    private static void WriteIco(Stream output, int[] sizes, Func<int, Bitmap> render)
    {
        var frames = new List<(int Size, byte[] PngBytes)>(sizes.Length);
        foreach (var sz in sizes)
        {
            using var bmp = render(sz);
            using var pngStream = new MemoryStream();
            bmp.Save(pngStream, ImageFormat.Png);
            frames.Add((sz, pngStream.ToArray()));
        }

        using var bw = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);

        // ICONDIR header (6 bytes)
        bw.Write((ushort)0); // Reserved
        bw.Write((ushort)1); // Type: 1 = Icon
        bw.Write((ushort)frames.Count); // Count of images

        var offset = 6 + (16 * frames.Count);
        foreach (var (sz, pngBytes) in frames)
        {
            bw.Write((byte)(sz >= 256 ? 0 : sz)); // Width (0 means 256)
            bw.Write((byte)(sz >= 256 ? 0 : sz)); // Height (0 means 256)
            bw.Write((byte)0);                    // ColorCount
            bw.Write((byte)0);                    // Reserved
            bw.Write((ushort)1);                  // Planes
            bw.Write((ushort)32);                 // BitCount
            bw.Write((uint)pngBytes.Length);      // BytesInRes
            bw.Write((uint)offset);               // ImageOffset
            offset += pngBytes.Length;
        }

        foreach (var (_, pngBytes) in frames)
        {
            bw.Write(pngBytes);
        }
    }

    /// <summary>Draws <see cref="SkillDialBrand"/> (the same geometry as <c>skilldial-logo.svg</c>) at the requested pixel size.</summary>
    public static Bitmap RenderHubBitmap(int size)
    {
        var bmp = NewCanvas(size, out var g);
        using (g)
        {
            var scale = size / SkillDialBrand.ViewBox;
            var inset = Snap(SkillDialBrand.TileInset * scale, size);
            var rect = new RectangleF(inset, inset, size - inset * 2, size - inset * 2);
            using (var path = CreateRoundedRectPath(rect, SkillDialBrand.TileRadius * scale))
            using (var tile = new SolidBrush(ColorTranslator.FromHtml(SkillDialBrand.TileColor)))
            {
                g.FillPath(tile, path);
            }

            var edgeWidth = SkillDialBrand.EdgeStroke * scale;
            var edgeRect = RectangleF.Inflate(rect, -edgeWidth / 2, -edgeWidth / 2);
            using (var edgePath = CreateRoundedRectPath(edgeRect, (SkillDialBrand.TileRadius - SkillDialBrand.EdgeStroke / 2) * scale))
            using (var edge = new Pen(Color.FromArgb((int)MathF.Round(255 * SkillDialBrand.EdgeOpacity), 255, 255, 255), edgeWidth))
            {
                g.DrawPath(edge, edgePath);
            }

            DrawModules(g, size, scale, 1f, ColorTranslator.FromHtml(SkillDialBrand.GlyphColor), ColorTranslator.FromHtml(SkillDialBrand.AccentColor));
        }
        return bmp;
    }

    /// <summary>
    /// Draws the glyph-only variant (the modules without the tile) in the colours for a light or dark surface. The tray
    /// uses it, so the mark sits on the taskbar like the other notification-area icons.
    /// </summary>
    public static Bitmap RenderGlyphBitmap(int size, bool darkSurface)
    {
        var (main, accent) = darkSurface ? SkillDialBrand.GlyphOnDark : SkillDialBrand.GlyphOnLight;
        var bmp = NewCanvas(size, out var g);
        using (g)
        {
            DrawModules(g, size, size / SkillDialBrand.ViewBox, SkillDialBrand.GlyphScale, ColorTranslator.FromHtml(main), ColorTranslator.FromHtml(accent));
        }
        return bmp;
    }

    /// <summary>The tray icon: the glyph-only mark for the current taskbar theme, at the size Windows asks for.</summary>
    public static Icon CreateTrayIcon(bool darkTaskbar)
    {
        var size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        try
        {
            using var ms = new MemoryStream();
            WriteIco(ms, [16, 20, 24, 32, 48], frame => RenderGlyphBitmap(frame, darkTaskbar));
            ms.Position = 0;
            return new Icon(ms, new Size(size, size));
        }
        catch
        {
            return CreateHubIcon(size);
        }
    }

    /// <summary>Whether the Windows taskbar uses the dark theme (Settings > Personalization > Colors > Windows mode).</summary>
    public static bool IsTaskbarDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is not int light || light == 0;
        }
        catch
        {
            return true;
        }
    }

    private static Bitmap NewCanvas(int size, out Graphics g)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        return bmp;
    }

    private static void DrawModules(Graphics g, int size, float scale, float glyphScale, Color main, Color accent)
    {
        using var mainBrush = new SolidBrush(main);
        using var accentBrush = new SolidBrush(accent);
        var center = SkillDialBrand.ViewBox / 2;
        foreach (var (x, y, isAccent) in SkillDialBrand.Modules)
        {
            float Map(float value) => Snap((center + (value - center) * glyphScale) * scale, size);
            var left = Map(x);
            var top = Map(y);
            var right = Map(x + SkillDialBrand.ModuleSize);
            var bottom = Map(y + SkillDialBrand.ModuleSize);
            using var path = CreateRoundedRectPath(RectangleF.FromLTRB(left, top, right, bottom), SkillDialBrand.ModuleRadius * glyphScale * scale);
            g.FillPath(isAccent ? accentBrush : mainBrush, path);
        }
    }

    /// <summary>
    /// Small icons snap module edges to whole pixels so the 1 px gaps between modules stay sharp at 16-48 px instead of
    /// blurring into one grey square. Large frames keep the exact geometry.
    /// </summary>
    private static float Snap(float value, int size) => size <= 48 ? MathF.Floor(value + 0.5f) : value;

    private static GraphicsPath CreateRoundedRectPath(RectangleF rect, float radius)
    {
        var diameter = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
