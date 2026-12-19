using System.Globalization;

namespace SkillSync.Daemon.Desktop;

/// <summary>
/// The single definition of the SkillDial mark: four rounded skill modules on a flat ink tile, the fourth one teal and
/// pulled slightly out, as if a module is being plugged into the library. <see cref="Svg"/> is written to
/// <c>wwwroot/img/skilldial-logo.svg</c> (header, favicon, welcome guide) and <c>docs/brand/skilldial-logo.svg</c> (README);
/// <see cref="SkillDialIconRenderer"/> draws the same geometry for the window, taskbar and installer icons, and the
/// glyph-only variant (no tile, colours chosen for the taskbar theme) for the tray. Coordinates are in a 64-unit square.
/// </summary>
public static class SkillDialBrand
{
    /// <summary>
    /// The icon file next to SkillDial.exe and used by the Start menu shortcut. Its name changes with the mark so
    /// Explorer's icon cache, which is keyed by path, cannot keep showing an older design.
    /// </summary>
    public const string IconFileName = "skilldial.ico";

    public const float ViewBox = 64f;
    public const float TileInset = 2f;
    public const float TileRadius = 14f;
    public const string TileColor = "#0F172A";
    public const string GlyphColor = "#F8FAFC";
    public const string AccentColor = "#2DD4BF";

    /// <summary>A faint inner edge keeps the ink tile visible on dark surfaces (dark taskbar, dark title bar, GitHub dark).</summary>
    public const float EdgeStroke = 1.5f;
    public const float EdgeOpacity = 0.16f;

    public const float ModuleSize = 18f;
    public const float ModuleRadius = 5f;

    /// <summary>The glyph-only variant is the same modules scaled up around the centre, with no tile.</summary>
    public const float GlyphScale = 1.2f;

    /// <summary>Glyph-only colours (main, accent) for a light surface such as a light taskbar.</summary>
    public static readonly (string Main, string Accent) GlyphOnLight = ("#0F172A", "#0D9488");

    /// <summary>Glyph-only colours (main, accent) for a dark surface such as a dark taskbar.</summary>
    public static readonly (string Main, string Accent) GlyphOnDark = ("#F1F5F9", "#2DD4BF");

    /// <summary>Top-left corners of the four modules; the last one is the teal module pulled out of the grid.</summary>
    public static readonly (float X, float Y, bool Accent)[] Modules =
    [
        (12f, 12f, false),
        (34f, 12f, false),
        (12f, 34f, false),
        (37f, 37f, true),
    ];

    public static string Svg()
    {
        static string F(float value) => MathF.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
        var size = ViewBox - TileInset * 2;
        var edgeInset = TileInset + EdgeStroke / 2;
        return
            "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 64 64\" role=\"img\" aria-label=\"SkillDial\">\n" +
            $"  <rect x=\"{F(TileInset)}\" y=\"{F(TileInset)}\" width=\"{F(size)}\" height=\"{F(size)}\" rx=\"{F(TileRadius)}\" fill=\"{TileColor}\"/>\n" +
            $"  <rect x=\"{F(edgeInset)}\" y=\"{F(edgeInset)}\" width=\"{F(ViewBox - edgeInset * 2)}\" height=\"{F(ViewBox - edgeInset * 2)}\" rx=\"{F(TileRadius - EdgeStroke / 2)}\" " +
            $"fill=\"none\" stroke=\"#fff\" stroke-opacity=\"{F(EdgeOpacity)}\" stroke-width=\"{F(EdgeStroke)}\"/>\n" +
            string.Concat(Modules.Select(module =>
                $"  <rect x=\"{F(module.X)}\" y=\"{F(module.Y)}\" width=\"{F(ModuleSize)}\" height=\"{F(ModuleSize)}\" rx=\"{F(ModuleRadius)}\" fill=\"{(module.Accent ? AccentColor : GlyphColor)}\"/>\n")) +
            "</svg>\n";
    }
}
