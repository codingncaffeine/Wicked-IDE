using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Wicked.Core.Themes;

namespace Wicked.Tests.Themes;

/// <summary>Firefox and Chrome themes: read from the files they come in, and laid onto the parts of Wicked's window.</summary>
public sealed class BrowserThemeTests
{
    /// <summary>A Firefox theme as its manifest writes one: CSS colors, some see-through.</summary>
    private const string Firefox = """
        {
          "manifest_version": 2, "name": "Harbor Night", "version": "1.2",
          "theme": {
            "images": { "theme_frame": "frame.png" },
            "colors": {
              "frame": "#0b1b2b", "tab_background_text": "rgb(200, 220, 240)",
              "toolbar": "rgba(255, 255, 255, 0.1)", "toolbar_text": "#f0f4f8",
              "tab_selected": "hsl(210, 40%, 25%)", "tab_text": "#ffffff", "tab_line": "#ffb000",
              "toolbar_field": "#06121e", "toolbar_field_text": "#dde6ee", "toolbar_field_border": "rgba(255,255,255,0.2)",
              "sidebar": "#102438", "sidebar_text": "#cfe0f0",
              "ntp_background": "#081420", "ntp_text": "#e8eef4",
              "popup": "#14283c"
            }
          }
        }
        """;

    /// <summary>A Chrome theme: colors as number lists, its name in a strings file.</summary>
    private const string Chrome = """
        {
          "manifest_version": 3, "name": "__MSG_themeName__", "default_locale": "en", "version": "3.0",
          "theme": {
            "colors": {
              "frame": [232, 226, 214], "toolbar": [250, 247, 240], "tab_text": [40, 36, 30], "tab_background_text": [90, 80, 66],
              "bookmark_text": [40, 36, 30], "ntp_background": [255, 253, 248], "ntp_text": [30, 28, 24],
              "omnibox_background": [255, 255, 255], "omnibox_text": [20, 20, 20], "ntp_link": [0, 102, 153]
            },
            "tints": { "buttons": [0.3, 0.5, 0.5] }
          }
        }
        """;

    private const string ChromeStrings = """{ "themename": { "message": "Sandstone" } }""";

    private static Dictionary<string, uint> Colors(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("colors").EnumerateObject().ToDictionary(p => p.Name, p => WickedTheme.ParseColor(p.Value.GetString())!.Value);
    }

    [Fact]
    public void AFirefoxThemeColorsEachPartThatPlaysTheSameRoleInWicked()
    {
        var (json, problem) = BrowserTheme.Convert(Firefox);

        Assert.Null(problem);
        var theme = WickedTheme.Parse(json!);
        Assert.Equal("Harbor Night", theme.Name);
        Assert.Equal(ThemeKind.Dark, theme.Kind);
        Assert.Equal("DarkPlus", theme.CodeTheme);
        var c = Colors(json!);
        // The frame is the window's own: the title bar, the side icons, the status bar and the strip the tabs sit in.
        Assert.All(new[] { "wicked.Brush.Ground", "wicked.Brush.TitleBar", "wicked.Brush.Rail", "wicked.Brush.StatusBar", "wicked.Brush.Tabs" }, k => Assert.Equal(0xFF0B1B2Bu, c[k]));
        Assert.Equal(0xFFC8DCF0u, c["wicked.Brush.TitleBar.Text"]);
        // A see-through toolbar is laid over the frame, as the browser draws it: a tenth of white on #0b1b2b is #233240,
        // give or take one step a channel for the alpha being kept in eight bits.
        var toolbar = c["wicked.Brush.Surface"];
        Assert.Equal(0xFFu, toolbar >> 24);
        Assert.All(new[] { (16, 0x23), (8, 0x32), (0, 0x40) }, x => Assert.InRange((int)((toolbar >> x.Item1) & 0xFF), x.Item2 - 1, x.Item2 + 1));
        // The selected tab, written as hsl(210, 40%, 25%).
        Assert.Equal(0xFF264059u, c["wicked.Brush.Tab.Active"]);
        Assert.Equal(0xFFFFFFFFu, c["wicked.Brush.Tab.Active.Text"]);
        Assert.Equal(0xFF102438u, c["wicked.Brush.SideBar"]);
        Assert.Equal(0xFFCFE0F0u, c["wicked.Brush.SideBar.Text"]);
        Assert.Equal(0xFF06121Eu, c["wicked.Brush.Raised"]);
        Assert.Equal(0xFF081420u, c["wicked.Brush.Editor"]);
        Assert.Equal(0xFF081420u, c["editor.background"]);
        Assert.Equal(0xFFE8EEF4u, c["editor.foreground"]);
        // The line on the selected tab is the accent.
        Assert.Equal(0xFFFFB000u, c["wicked.Brush.Accent"]);
        Assert.Equal(0x2EFFB000u, c["wicked.Brush.Accent.Subtle"]);

        // Laid over a built-in theme, every part reads: the ink Wicked works out is readable on what the theme gave.
        var tokens = theme.Tokens(new Dictionary<string, uint>());
        Assert.True(WickedTheme.Contrast(tokens["Brush.Text"], tokens["Brush.Surface"]) >= 4.5);
        Assert.True(WickedTheme.Contrast(tokens["Brush.SideBar.Text"], tokens["Brush.SideBar"]) >= 4.5);
        Assert.True(WickedTheme.Contrast(tokens["Brush.Tab.Active.Text"], tokens["Brush.Tab.Active"]) >= 4.5);
        Assert.True(WickedTheme.Contrast(tokens["Brush.Text.OnAccent"], tokens["Brush.Accent"]) >= 4.5);
    }

    [Fact]
    public void AChromeThemeReadsItsNumberListsAndItsNameFromItsStrings()
    {
        var (json, problem) = BrowserTheme.Convert(Chrome, ChromeStrings);

        Assert.Null(problem);
        var theme = WickedTheme.Parse(json!);
        Assert.Equal("Sandstone", theme.Name);
        Assert.Equal(ThemeKind.Light, theme.Kind);
        Assert.Equal("LightPlus", theme.CodeTheme);
        var c = Colors(json!);
        Assert.Equal(0xFFE8E2D6u, c["wicked.Brush.TitleBar"]);
        Assert.Equal(0xFFFAF7F0u, c["wicked.Brush.Surface"]);
        Assert.Equal(0xFF28241Eu, c["wicked.Brush.Text"]);
        Assert.Equal(0xFFFFFFFFu, c["wicked.Brush.Raised"]);
        Assert.Equal(0xFFFFFDF8u, c["wicked.Brush.Editor"]);
        Assert.Equal(0xFF006699u, c["wicked.Brush.Accent"]);
        // Without its strings the name is not left as the key.
        Assert.Equal("Browser theme", WickedTheme.Parse(BrowserTheme.Convert(Chrome).Json!).Name);
    }

    [Theory]
    [InlineData("#abc", 0xFFAABBCCu)]
    [InlineData("#11223380", 0x80112233u)]
    [InlineData("rgb(255, 0, 128)", 0xFFFF0080u)]
    [InlineData("rgb(100% 0% 50%)", 0xFFFF0080u)]
    [InlineData("rgba(10,20,30,0.5)", 0x800A141Eu)]
    [InlineData("rgb(10 20 30 / 50%)", 0x800A141Eu)]
    [InlineData("hsl(0, 100%, 50%)", 0xFFFF0000u)]
    [InlineData("hsla(120deg, 100%, 25%, 1)", 0xFF008000u)]
    [InlineData("White", 0xFFFFFFFFu)]
    public void AColorIsReadAsBrowserThemesWriteThem(string text, uint expected) => Assert.Equal(expected, BrowserTheme.ParseColor(text));

    [Theory]
    [InlineData("a nice blue")]
    [InlineData("rgb(1,2)")]
    [InlineData("var(--x)")]
    public void WhatIsNotAColorIsNotGuessedAt(string text) => Assert.Null(BrowserTheme.ParseColor(text));

    [Theory]
    [InlineData("""{ "name": "An extension", "background": { "scripts": [ "a.js" ] } }""", "not a browser theme")]
    [InlineData("""{ "name": "Pictures only", "theme": { "images": { "theme_frame": "a.png" } } }""", "no frame or toolbar color")]
    [InlineData("{ nope", "could not be read")]
    public void AManifestThatIsNotAUsableThemeSaysWhy(string manifest, string expected)
    {
        var (json, problem) = BrowserTheme.Convert(manifest);

        Assert.Null(json);
        Assert.Contains(expected, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void TextAThemeMakesUnreadableIsReplacedWithInkThatReads()
    {
        // Gray text on a gray toolbar (a theme that leans on its pictures): Wicked's panels are flat, so the ink is worked out.
        var (json, _) = BrowserTheme.Convert("""{ "name": "Fog", "theme": { "colors": { "frame": "#808080", "toolbar": "#8a8a8a", "toolbar_text": "#909090", "tab_background_text": "#7a7a7a" } } }""");

        var c = Colors(json!);
        Assert.True(WickedTheme.Contrast(c["wicked.Brush.Text"], c["wicked.Brush.Surface"]) >= 4.5);
        Assert.True(WickedTheme.Contrast(c["wicked.Brush.TitleBar.Text"], c["wicked.Brush.TitleBar"]) >= 4.5);
    }

    private static string Archive(string path, string manifest, string? messages = null, byte[]? header = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            Add("manifest.json", manifest);
            if (messages is not null) Add("_locales/en/messages.json", messages);
        }

        File.WriteAllBytes(path, [.. header ?? [], .. buffer.ToArray()]);
        return path;
    }

    [Fact]
    public void TheManifestIsReadFromAnXpiAZipACrxBehindItsHeaderAndABareFile()
    {
        using var profile = new TempProfile();
        Directory.CreateDirectory(profile.Root);
        var xpi = Archive(Path.Combine(profile.Root, "harbor.xpi"), Firefox);
        var crx = Archive(Path.Combine(profile.Root, "sandstone.crx"), Chrome, ChromeStrings, header: [.. "Cr24"u8, 3, 0, 0, 0, 16, 0, 0, 0, .. new byte[16]]);
        var folder = Directory.CreateDirectory(Path.Combine(profile.Root, "unpacked", "_locales", "en")).Parent!.Parent!.FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), Chrome);
        File.WriteAllText(Path.Combine(folder, "_locales", "en", "messages.json"), ChromeStrings);
        var notATheme = Path.Combine(profile.Root, "notes.zip");
        File.WriteAllText(notATheme, "just text");

        Assert.Contains("Harbor Night", BrowserTheme.ReadManifest(xpi)!.Value.Manifest, StringComparison.Ordinal);
        var fromCrx = BrowserTheme.ReadManifest(crx)!.Value;
        Assert.Equal("Sandstone", WickedTheme.Parse(BrowserTheme.Convert(fromCrx.Manifest, fromCrx.Messages).Json!).Name);
        var bare = BrowserTheme.ReadManifest(Path.Combine(folder, "manifest.json"))!.Value;
        Assert.Equal("Sandstone", WickedTheme.Parse(BrowserTheme.Convert(bare.Manifest, bare.Messages).Json!).Name);
        Assert.Null(BrowserTheme.ReadManifest(notATheme));
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AFirefoxThemeImportedFromItsFileColorsTheRealWindow()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.txt"), "a");
        var xpi = Archive(Path.Combine(profile.Root, "harbor.xpi"), Firefox);
        await Ui.Run(() =>
        {
            var (window, shell) = WorkbenchWindowTests.OpenWorkbench(profile, root);
            try
            {
                var start = shell.StartAsync();
                Assert.True(Ui.PumpUntil(() => start.IsCompleted, 10));
                WorkbenchWindowTests.OpenByClicks(window, shell, "a.txt");

                var import = shell.Themes.ImportAsync(xpi);
                Assert.True(Ui.PumpUntil(() => import.IsCompleted, 10), "the import did not finish");
                Assert.Equal("Harbor Night", import.Result);
                Assert.True(File.Exists(Path.Combine(profile.Paths.Config, "themes", "harbor-night.json")));
                // It is one of the themes now, as an imported VS Code theme is, and it is chosen the way the picker chooses.
                var chosen = shell.UpdateSettingsAsync(s => s with { ColorTheme = "Harbor Night" });
                Assert.True(Ui.PumpUntil(() => chosen.IsCompleted && shell.Themes.Current?.Name == "Harbor Night", 10), "the theme was not put in force");
                Ui.Pump(0.5);
                Assert.Equal(0xFF081420u, Wicked.App.Editor.EditorServices.Ready.Result.EditorTheme.Background);

                uint Ground(string name) => window.GetVisualDescendants().OfType<Control>().First(c => c.Name == name) switch
                {
                    Border { Background: ISolidColorBrush b } => b.Color.ToUInt32(),
                    Panel { Background: ISolidColorBrush b } => b.Color.ToUInt32(),
                    _ => 0,
                };
                Assert.Equal(0xFF0B1B2Bu, Ground("TitleBar"));
                Assert.Equal(0xFF0B1B2Bu, Ground("RailGround"));
                Assert.Equal(0xFF0B1B2Bu, Ground("StatusGround"));
                Assert.Equal(0xFF102438u, Ground("SidePanel"));
                Assert.Equal(0xFF102438u, Ground("Assistant"));
                var tab = window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("tab") && b.Classes.Contains("active") && b.IsEffectivelyVisible);
                Assert.Equal(0xFF264059u, ((ISolidColorBrush)tab.Background!).Color.ToUInt32());
                Wicked.Tests.Models.ModelsUi.Shot(window, "theme-firefox");

                // A file that is no theme says so and changes nothing.
                var notes = Path.Combine(profile.Root, "notes.txt");
                File.WriteAllText(notes, "hello");
                var bad = shell.Themes.ImportAsync(notes);
                Assert.True(Ui.PumpUntil(() => bad.IsCompleted, 5));
                Assert.IsType<IOException>(bad.Exception!.GetBaseException());
            }
            finally
            {
                var services = Wicked.App.Editor.EditorServices.Ready.Result;
                shell.Themes.Apply(shell.Themes.Find("Wicked Dark"), services); // what a window no test has themed draws with
                services.Apply(new Wicked.Core.Settings.WickedSettings());
                window.Close();
            }

            return 0;
        });
    }
}
