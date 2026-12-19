using System.Drawing;
using System.Security.Cryptography;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Desktop;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>Custom skill badges stay in SkillDial's side files, and one brand mark is used on every surface.</summary>
public sealed class SkillAppearanceAndBrandTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-appearance-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task IconsAndImagesNeverTouchTheSkillOrAnyAiToolFolder()
    {
        foreach (var tool in new[] { ".claude", ".codex", ".gemini", ".cursor", ".agents" }) Directory.CreateDirectory(Path.Combine(_root, tool));
        var discovery = new ProviderDiscoveryService(_root);
        await using var engine = new SyncEngine(discovery);
        await engine.CreateSkillAsync(new CanonicalSkillModel
        {
            Name = "imported-ui", Title = "Imported UI", Description = "From upstream", InstructionsMarkdown = "Body.",
            Passthrough = { ["import_source"] = "acme/skills", ["import_hash"] = "upstream-fingerprint", ["import_content_hash"] = "local-fingerprint" }
        }, "test");
        var before = Snapshot();
        var revision = engine.GetSkill("imported-ui")!.Revision;

        var appearance = new SkillAppearanceService(discovery);
        appearance.SetIcon("imported-ui", "terminal");
        Assert.Equal("terminal", appearance.Get("imported-ui")!.Icon);
        appearance.SetImage("imported-ui", "data:image/png;base64," + Convert.ToBase64String(Png));
        var stored = appearance.Get("imported-ui")!;
        Assert.Null(stored.Icon);
        Assert.EndsWith(".png", stored.Image);
        Assert.True(File.Exists(Path.Combine(appearance.Root, "images", stored.Image!)));
        var listed = Assert.Single(appearance.List());
        Assert.Contains("data:image/png;base64,", System.Text.Json.JsonSerializer.Serialize(listed.Value));

        // Only ~/.skilldial/appearance changed: the canonical skill, its fingerprints and every AI tool folder are byte-identical.
        var after = Snapshot();
        Assert.Equal(before, after);
        var skill = engine.GetSkill("imported-ui")!;
        Assert.Equal(revision, skill.Revision);
        Assert.Equal("upstream-fingerprint", skill.Passthrough["import_hash"]?.ToString());
        Assert.Equal("local-fingerprint", skill.Passthrough["import_content_hash"]?.ToString());
        Assert.False(skill.Passthrough.ContainsKey("icon"));

        Assert.True(appearance.Reset("imported-ui"));
        Assert.Null(appearance.Get("imported-ui"));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(appearance.Root, "images")));
        Assert.False(appearance.Reset("imported-ui"));
    }

    [Fact]
    public void SharedImagesSurviveUntilTheLastSkillResets()
    {
        var appearance = new SkillAppearanceService(new ProviderDiscoveryService(_root));
        var data = Convert.ToBase64String(Png);
        var first = appearance.SetImage("one", data).Image!;
        Assert.Equal(first, appearance.SetImage("two", data).Image);
        appearance.Reset("one");
        Assert.True(File.Exists(Path.Combine(appearance.Root, "images", first)));
        appearance.SetIcon("two", "rocket");
        Assert.False(File.Exists(Path.Combine(appearance.Root, "images", first)));
    }

    [Theory]
    [InlineData("PHN2Zz48L3N2Zz4=")] // <svg></svg>: scripts could hide in SVG, so only raster formats are accepted.
    [InlineData("not base64 at all")]
    [InlineData("")]
    public void RejectsAnythingThatIsNotAPngJpegOrWebp(string data)
    {
        var appearance = new SkillAppearanceService(new ProviderDiscoveryService(_root));
        Assert.Throws<ArgumentException>(() => appearance.SetImage("skill", data));
        Assert.Throws<ArgumentException>(() => appearance.SetIcon("skill", "../escape"));
        Assert.Throws<ArgumentException>(() => appearance.SetImage("skill", Convert.ToBase64String(new byte[SkillAppearanceService.MaxImageBytes + 1])));
        Assert.Empty(appearance.List());
    }

    [Fact]
    public void TheSameBrandMarkIsCheckedInForEverySurface()
    {
        var repository = RepositoryRoot();
        var daemon = Path.Combine(repository, "src", "SkillSync.Daemon");
        var svg = SkillDialBrand.Svg();
        Assert.Equal(svg, File.ReadAllText(Path.Combine(daemon, "wwwroot", "img", "skilldial-logo.svg")).ReplaceLineEndings("\n"));
        Assert.Equal(svg, File.ReadAllText(Path.Combine(repository, "docs", "brand", "skilldial-logo.svg")).ReplaceLineEndings("\n"));

        var index = File.ReadAllText(Path.Combine(daemon, "wwwroot", "index.html"));
        Assert.Contains("<link rel=\"icon\" type=\"image/svg+xml\" href=\"/img/skilldial-logo.svg\">", index);
        Assert.Contains("class=\"brand-logo\" src=\"/img/skilldial-logo.svg\"", index);
        Assert.DoesNotContain("brand-mark", index);
        Assert.Contains("docs/brand/skilldial-logo.svg", File.ReadAllText(Path.Combine(repository, "README.md")));
        var setup = File.ReadAllText(Path.Combine(repository, "installer", "SkillDial.iss"));
        Assert.Contains($@"SetupIconFile={{#Payload}}\{SkillDialBrand.IconFileName}", setup);
        Assert.Contains($@"IconFilename: ""{{app}}\{SkillDialBrand.IconFileName}""", setup);
        Assert.Contains($"<ApplicationIcon Condition=\"Exists('{SkillDialBrand.IconFileName}')\">{SkillDialBrand.IconFileName}</ApplicationIcon>",
            File.ReadAllText(Path.Combine(daemon, "SkillSync.Daemon.csproj")));
        Assert.Contains($"'{SkillDialBrand.IconFileName}'", File.ReadAllText(Path.Combine(repository, "build-installer.ps1")));
        Assert.False(File.Exists(Path.Combine(daemon, "skillhub-v2.ico")), "the previous icon must not stay checked in");

        // The checked-in .ico holds the modular grid at 16-256 px: three white modules and a teal one on the ink tile.
        var frames = IconFrames(File.ReadAllBytes(Path.Combine(daemon, SkillDialBrand.IconFileName)));
        Assert.Equal([16, 32, 48, 64, 256], frames.Keys.Order().ToArray());
        using var large = new Bitmap(new MemoryStream(frames[256]));
        AssertWhite(large.GetPixel(84, 84));
        AssertWhite(large.GetPixel(172, 84));
        AssertWhite(large.GetPixel(84, 172));
        AssertTeal(large.GetPixel(184, 184));
        AssertInk(large.GetPixel(128, 128));
        Assert.Equal(0, large.GetPixel(0, 0).A);

        // At 16 px the gap between the modules stays a whole ink pixel instead of blurring away.
        using var small = new Bitmap(new MemoryStream(frames[16]));
        AssertInk(small.GetPixel(8, 5));
        AssertWhite(small.GetPixel(5, 5));
        AssertTeal(small.GetPixel(11, 11));

        using var rendered = SkillDialIconRenderer.RenderHubBitmap(256);
        AssertInk(rendered.GetPixel(128, 128));
        AssertTeal(rendered.GetPixel(184, 184));
    }

    [Fact]
    public void TheTrayGlyphHasNoTileAndFollowsTheTaskbarTheme()
    {
        using var dark = SkillDialIconRenderer.RenderGlyphBitmap(64, darkSurface: true);
        using var light = SkillDialIconRenderer.RenderGlyphBitmap(64, darkSurface: false);
        Assert.Equal(0, dark.GetPixel(32, 32).A);
        Assert.Equal(0, dark.GetPixel(2, 2).A);
        AssertWhite(dark.GetPixel(18, 18));
        AssertTeal(dark.GetPixel(48, 48));
        var ink = light.GetPixel(18, 18);
        Assert.True(ink.A == 255 && ink.R < 40 && ink.G < 40, "the glyph should be ink on a light taskbar, was " + ink);
        var teal = light.GetPixel(48, 48);
        Assert.True(teal.A == 255 && teal.G > teal.R + 80, "the accent should stay teal on a light taskbar, was " + teal);
    }

    private static void AssertTeal(Color color) => Assert.True(color.A > 240 && color.G > 180 && color.B > 160 && color.R < 90, "expected teal, was " + color);

    private static void AssertInk(Color color) => Assert.True(color.A > 240 && color.R < 40 && color.G < 40 && color.B < 60, "expected the ink tile, was " + color);

    private static void AssertWhite(Color color) => Assert.True(color.R > 240 && color.G > 240 && color.B > 240 && color.A > 240, "expected white, was " + color);

    private static Dictionary<int, byte[]> IconFrames(byte[] ico)
    {
        var count = BitConverter.ToUInt16(ico, 4);
        var frames = new Dictionary<int, byte[]>();
        for (var index = 0; index < count; index++)
        {
            var entry = 6 + 16 * index;
            var size = ico[entry] == 0 ? 256 : ico[entry];
            var length = (int)BitConverter.ToUInt32(ico, entry + 8);
            var offset = (int)BitConverter.ToUInt32(ico, entry + 12);
            frames[size] = ico[offset..(offset + length)];
        }
        return frames;
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "SkillSync.sln"))) return directory.FullName;
        throw new DirectoryNotFoundException("SkillSync.sln was not found above " + AppContext.BaseDirectory);
    }

    /// <summary>Every file outside ~/.skilldial/appearance with its content hash.</summary>
    private Dictionary<string, string> Snapshot()
    {
        var appearance = Path.Combine(_root, ".skilldial", "appearance") + Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(path => !path.StartsWith(appearance, StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(path => Path.GetRelativePath(_root, path), path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
