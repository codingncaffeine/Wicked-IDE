using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Wicked.App.Editor;
using Wicked.App.Themes;
using Wicked.Core.Themes;

namespace Wicked.Tests.Themes;

/// <summary>The window themes: readable (WCAG contrast), VS Code's files understood, and switched live in the window.</summary>
public sealed class ThemeTests
{
    private static readonly string[] Names =
    [
        "Nordic", "Nordic Light", "Wicked Dark", "Wicked Light", "Ember", "Neon", "Paper", "High Contrast",
        "GitHub Dark", "GitHub Light", "One Dark", "Dracula", "Monokai", "Ayu Dark", "Ayu Mirage", "Ayu Light", "Tokyo Night", "Tokyo Night Storm",
        "Catppuccin Mocha", "Catppuccin Latte", "Night Owl", "Solarized Dark", "Solarized Light", "Gruvbox Dark", "Gruvbox Light", "Rosé Pine", "Rosé Pine Dawn",
    ];

    private static double Hue(uint argb)
    {
        var (r, g, b) = (((argb >> 16) & 0xFF) / 255.0, ((argb >> 8) & 0xFF) / 255.0, (argb & 0xFF) / 255.0);
        var (max, min) = (Math.Max(r, Math.Max(g, b)), Math.Min(r, Math.Min(g, b)));
        if (max - min < 0.001) return 0;
        var hue = max == r ? (g - b) / (max - min) % 6 : max == g ? (b - r) / (max - min) + 2 : (r - g) / (max - min) + 4;
        return (hue * 60 + 360) % 360;
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheTintsOfEveryBuiltInThemeAreFaintAndInTheAccentsOwnColor()
    {
        // The tint behind a selected row and the editor's selection are the accent at a low alpha. Written alpha first in
        // files read alpha last, they came out as a nearly solid color of another hue: teal under a purple accent.
        using var profile = new TempProfile();
        var problems = await Ui.Run(() =>
        {
            var service = new ThemeService(profile.Paths);
            var found = new List<string>();
            foreach (var theme in service.Builtins)
            {
                var t = service.TokensOf(theme);
                var accent = t["Brush.Accent"];
                foreach (var (name, tint) in new[] { ("Brush.Accent.Subtle", t["Brush.Accent.Subtle"]), ("editor.selectionBackground", theme.Colors["editor.selectionBackground"]) })
                {
                    var alpha = tint >> 24;
                    if (alpha > 0x99) found.Add($"{theme.Name}: {name} is nearly solid (alpha {alpha:X2})");
                    var apart = Math.Abs(Hue(tint) - Hue(accent));
                    if (Math.Min(apart, 360 - apart) > 30) found.Add($"{theme.Name}: {name} is {Hue(tint):0}°, the accent {Hue(accent):0}°");
                }

                foreach (var name in new[] { "Brush.Match", "Brush.Inserted", "Brush.Removed" })
                {
                    if (t[name] >> 24 > 0x99) found.Add($"{theme.Name}: {name} is nearly solid");
                }
            }

            return found;
        });
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// The themes made from well-known palettes are written by tools/themes/make.py, which also keeps them readable: a
    /// file changed by hand, or a palette changed without writing the files again, is told apart here.
    /// </summary>
    [Fact]
    public async Task TheThemesMadeFromPalettesAreWhatTheirGeneratorWrites()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the name python3 can be a placeholder there that only points to a store");
        string? root = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null && root is null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Wicked.slnx"))) root = dir.FullName;
        }

        var script = root is null ? null : Path.Combine(root, "tools", "themes", "make.py");
        Assert.SkipUnless(script is not null && File.Exists(script), "the generator is not beside these tests");
        var python = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(folder => new[] { "python3", "python3.exe" }.Select(name => Path.Combine(folder, name))).FirstOrDefault(File.Exists);
        Assert.SkipUnless(python is not null, "python3 is not installed here");
        var info = new System.Diagnostics.ProcessStartInfo(python!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-I", script!, "--check" }) info.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(info)!;
        var said = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken) + await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, said);
        Assert.Contains("19 themes match", said, StringComparison.Ordinal);
    }

    /// <summary>
    /// Putting a theme in force changes the window's colors in one step: the window is told a handful of times that its
    /// resources changed, not once for each of the theme's eighty or so brushes (which made every control look all of
    /// its colors up that many times, and a start slower with every window a test run had opened).
    /// </summary>
    [Trait("Tier", "Window")]
    [Fact]
    public async Task AThemeIsPutInForceInOneStep()
    {
        using var profile = new TempProfile();
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            var services = EditorServices.Ready.Result;
            shell.Themes.Apply(shell.Themes.Find("Nordic"), services);
            var told = 0;
            window.ResourcesChanged += (_, _) => told++;
            shell.Themes.Apply(shell.Themes.Find("Tokyo Night"), services);
            Assert.InRange(told, 1, 12);
            // And it is in force: a token reads as the new theme's, here and after the next theme.
            Assert.True(Application.Current!.TryGetResource("Brush.Editor", Application.Current.ActualThemeVariant, out var editor));
            Assert.Equal(Color.Parse("#1A1B26"), ((ISolidColorBrush)editor!).Color);
            shell.Themes.Apply(shell.Themes.Find("Dracula"), services);
            Assert.True(Application.Current.TryGetResource("Brush.Editor", Application.Current.ActualThemeVariant, out editor));
            Assert.Equal(Color.Parse("#282A36"), ((ISolidColorBrush)editor!).Color);
            // One dictionary holds the theme in force, however many themes have been applied.
            Assert.Single(Application.Current.Resources.MergedDictionaries.OfType<ResourceDictionary>(), d => d.ContainsKey("Wicked.Theme.InForce"));
            shell.Themes.Apply(shell.Themes.Find("Nordic"), services);
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task EveryBuiltInThemeIsReadable()
    {
        using var profile = new TempProfile();
        var failures = await Ui.Run(() =>
        {
            var service = new ThemeService(profile.Paths);
            Assert.Equal(Names, service.Builtins.Select(t => t.Name));
            var problems = new List<string>();
            foreach (var theme in service.Builtins)
            {
                var t = service.TokensOf(theme);
                var hc = theme.Kind == ThemeKind.HighContrast;
                void Need(string fg, string bg, double min)
                {
                    var ratio = WickedTheme.Contrast(t[fg], t[bg]);
                    if (ratio < min) problems.Add($"{theme.Name}: {fg} on {bg} is {ratio:0.00}, needs {min}");
                }

                foreach (var surface in new[] { "Brush.Surface", "Brush.Editor", "Brush.Raised", "Brush.Ground" })
                {
                    Need("Brush.Text", surface, hc ? 7 : 4.5);
                    Need("Brush.Text.Secondary", surface, hc ? 7 : 4.5);
                    Need("Brush.Text.Muted", surface, 3);
                }

                Need("Brush.Accent", "Brush.Surface", 3);
                Need("Brush.Text.OnAccent", "Brush.Accent", 4.5);
                // A file's state is read on its name: in the side bar, on the tab strip and on the open tab.
                foreach (var mark in new[] { "Brush.Mark.Added", "Brush.Mark.Untracked", "Brush.Mark.Modified", "Brush.Mark.Deleted", "Brush.Mark.Renamed", "Brush.Mark.Conflict" })
                {
                    foreach (var under in new[] { "Brush.SideBar", "Brush.Tabs", "Brush.Tab.Active" }) Need(mark, under, 3);
                }

                Need("Brush.Danger", "Brush.Surface", 3);
                Need("Brush.Warning", "Brush.Surface", 3);
                Need("Brush.Success", "Brush.Surface", 3);
                if (WickedTheme.Contrast(theme.Colors["editor.foreground"], theme.Colors["editor.background"]) < (hc ? 7 : 4.5)) problems.Add($"{theme.Name}: the editor's text");
            }

            return problems;
        });
        Assert.Empty(failures);
    }

    [Fact]
    public void AVsCodeThemeReadsAndWhatItLeavesOutIsWorkedOut()
    {
        var theme = WickedTheme.Parse("""
            {
              // a VS Code theme: comments allowed
              "name": "Sample", "type": "light",
              "colors": { "editor.background": "#FAFAFA", "sideBar.background": "#F0F0F0", "foreground": "#222", "button.background": "#0066CCFF", "list.focusBackground": "#0066CC33" },
              "tokenColors": [ { "scope": "keyword", "settings": { "foreground": "#AA00AA" } } ],
            }
            """);
        Assert.Equal(ThemeKind.Light, theme.Kind);
        Assert.Equal(0xFF222222u, theme.Colors["foreground"]);
        Assert.Equal(0x330066CCu, theme.Colors["list.focusBackground"]);
        Assert.NotNull(theme.TokenColorsJson);
        var tokens = theme.Tokens(new Dictionary<string, uint>());
        Assert.Equal(0xFFFAFAFAu, tokens["Brush.Editor"]);
        Assert.Equal(0xFFF0F0F0u, tokens["Brush.Surface"]);
        Assert.Equal(0xFF0066CCu, tokens["Brush.Accent"]);
        Assert.Equal(0x330066CCu, tokens["Brush.Accent.Subtle"]);                 // translucent where it is meant to be
        Assert.True(WickedTheme.Contrast(tokens["Brush.Hover"], tokens["Brush.Surface"]) > 1.02);   // worked out: a step toward the ink
        Assert.Equal(0xFFFFFFFFu, tokens["Brush.Text.OnAccent"]);
        Assert.Null(WickedTheme.ParseColor("red"));
        Assert.Equal(0x80112233u, WickedTheme.ParseColor("#11223380"));
    }

    /// <summary>A VS Code theme that gives every part of the window a color no other part has.</summary>
    private const string Patchwork = """
        {
          "name": "Patchwork", "type": "dark",
          "colors": {
            "editor.background": "#101010", "foreground": "#EEEEEE",
            "titleBar.activeBackground": "#200000", "titleBar.activeForeground": "#FF9999",
            "activityBar.background": "#002000", "activityBar.foreground": "#99FF99", "activityBar.inactiveForeground": "#559955",
            "statusBar.background": "#000020", "statusBar.foreground": "#9999FF",
            "sideBar.background": "#202000", "sideBar.foreground": "#FFFF99",
            "panel.background": "#200020",
            "editorGroupHeader.tabsBackground": "#002020", "tab.inactiveForeground": "#559999",
            "tab.activeBackground": "#303030", "tab.activeForeground": "#FFFFFF",
            "input.background": "#402000", "input.foreground": "#FFCC99", "input.border": "#804000",
            "button.background": "#004080", "button.foreground": "#CCE6FF", "button.hoverBackground": "#0055AA",
            "list.activeSelectionBackground": "#400040", "list.activeSelectionForeground": "#FFCCFF", "list.hoverBackground": "#2A002A",
            "menu.background": "#003030", "menu.foreground": "#CCFFFF",
            "badge.background": "#404000", "badge.foreground": "#FFFFCC",
            "terminal.ansiGreen": "#00AA00", "editorWarning.foreground": "#AAAA00", "errorForeground": "#AA0000"
          }
        }
        """;

    /// <summary>
    /// A file's state on its name takes the colors the theme has for it (VS Code's gitDecoration keys), not the theme's
    /// loud green and red. A theme that names none gets its own green, yellow and red moved toward its text, never the
    /// colors of the theme it is laid over.
    /// </summary>
    [Fact]
    public void AFilesStateIsColoredAsTheThemeColorsItAndQuietlyWhenTheThemeNamesNoColorForIt()
    {
        var floor = WickedTheme.PartTokens.ToDictionary(t => t, _ => 0xFFABCDEFu);
        foreach (var basic in new[] { "Brush.Accent", "Brush.Accent.Hover", "Brush.Accent.Subtle", "Brush.Text.OnAccent", "Brush.Border", "Brush.Hover", "Brush.Raised", "Brush.Text.Secondary", "Brush.Text.Muted", "Brush.Success", "Brush.Warning", "Brush.Danger" }) floor[basic] = 0xFFABCDEFu;
        var named = WickedTheme.Parse("""
            { "name": "Named", "type": "dark", "colors": { "editor.background": "#101010", "sideBar.background": "#181818", "foreground": "#EEEEEE", "terminal.ansiGreen": "#00FF00",
              "gitDecoration.untrackedResourceForeground": "#449DAB", "gitDecoration.modifiedResourceForeground": "#6183BB",
              "gitDecoration.deletedResourceForeground": "#FF000080", "gitDecoration.conflictingResourceForeground": "#E0AF68" } }
            """).Tokens(floor);
        Assert.Equal(0xFF00FF00u, named["Brush.Success"]);
        Assert.Equal(0xFF449DABu, named["Brush.Mark.Untracked"]);
        Assert.Equal(0xFF449DABu, named["Brush.Mark.Added"]);          // the nearest state the theme does name
        Assert.Equal(0xFF6183BBu, named["Brush.Mark.Modified"]);
        Assert.Equal(0xFFE0AF68u, named["Brush.Mark.Conflict"]);
        Assert.Equal(0xFFu, named["Brush.Mark.Deleted"] >> 24);         // a see-through color is laid on the surface

        var plain = WickedTheme.Parse("""
            { "name": "Plain", "type": "dark", "colors": { "editor.background": "#101010", "sideBar.background": "#181818", "foreground": "#EEEEEE", "terminal.ansiGreen": "#00FF00",
              "editorWarning.foreground": "#FFFF00", "errorForeground": "#FF0000" } }
            """).Tokens(floor);
        Assert.Equal(WickedTheme.Mix(0xFF00FF00u, 0xFFEEEEEEu, 0.3), plain["Brush.Mark.Untracked"]);
        Assert.Equal(WickedTheme.Mix(0xFFFFFF00u, 0xFFEEEEEEu, 0.3), plain["Brush.Mark.Modified"]);
        Assert.Equal(WickedTheme.Mix(0xFFFF0000u, 0xFFEEEEEEu, 0.3), plain["Brush.Mark.Deleted"]);
        Assert.NotEqual(0xFF00FF00u, plain["Brush.Mark.Untracked"]);
        Assert.DoesNotContain(0xFFABCDEFu, new[] { plain["Brush.Mark.Added"], plain["Brush.Mark.Untracked"], plain["Brush.Mark.Modified"], plain["Brush.Mark.Deleted"], plain["Brush.Mark.Conflict"] });
    }

    [Fact]
    public void EachPartOfTheWindowTakesItsOwnColorFromAVsCodeThemeAndTheThemesOwnBaseWhenItNamesNone()
    {
        // The floor a theme is laid over: another theme's parts, which must never show through.
        var floor = WickedTheme.PartTokens.ToDictionary(t => t, _ => 0xFFABCDEFu);
        foreach (var basic in new[] { "Brush.Accent", "Brush.Accent.Hover", "Brush.Accent.Subtle", "Brush.Text.OnAccent", "Brush.Border", "Brush.Hover", "Brush.Raised", "Brush.Text.Secondary", "Brush.Text.Muted" }) floor[basic] = 0xFF123456;
        var tokens = WickedTheme.Parse(Patchwork).Tokens(floor);

        Assert.Equal(0xFF200000u, tokens["Brush.TitleBar"]);
        Assert.Equal(0xFFFF9999u, tokens["Brush.TitleBar.Text"]);
        Assert.Equal(0xFF002000u, tokens["Brush.Rail"]);
        Assert.Equal(0xFF559955u, tokens["Brush.Rail.Text"]);
        Assert.Equal(0xFF99FF99u, tokens["Brush.Rail.Active.Text"]);
        Assert.Equal(0xFF000020u, tokens["Brush.StatusBar"]);
        Assert.Equal(0xFF9999FFu, tokens["Brush.StatusBar.Text"]);
        Assert.Equal(0xFF202000u, tokens["Brush.SideBar"]);
        Assert.Equal(0xFFFFFF99u, tokens["Brush.SideBar.Text"]);
        Assert.Equal(0xFF200020u, tokens["Brush.Panel"]);
        Assert.Equal(0xFF202000u, tokens["Brush.Assistant"]); // VS Code draws its second side bar as the first
        Assert.Equal(0xFF002020u, tokens["Brush.Tabs"]);
        Assert.Equal(0xFF559999u, tokens["Brush.Tab.Text"]);
        Assert.Equal(0xFF303030u, tokens["Brush.Tab.Active"]);
        Assert.Equal(0xFFFFFFFFu, tokens["Brush.Tab.Active.Text"]);
        Assert.Equal((0xFF402000u, 0xFFFFCC99u, 0xFF804000u), (tokens["Brush.Input"], tokens["Brush.Input.Text"], tokens["Brush.Input.Border"]));
        Assert.Equal((0xFF004080u, 0xFFCCE6FFu, 0xFF0055AAu), (tokens["Brush.Button"], tokens["Brush.Button.Text"], tokens["Brush.Button.Hover"]));
        Assert.Equal((0xFF400040u, 0xFFFFCCFFu, 0xFF2A002Au), (tokens["Brush.List.Selected"], tokens["Brush.List.Selected.Text"], tokens["Brush.List.Hover"]));
        Assert.Equal((0xFF003030u, 0xFFCCFFFFu), (tokens["Brush.Menu"], tokens["Brush.Menu.Text"]));
        Assert.Equal((0xFF404000u, 0xFFFFFFCCu), (tokens["Brush.Badge"], tokens["Brush.Badge.Text"]));

        // A theme that names no part: each part is the theme's own ground, surface, editor or ink, never the floor's.
        var plain = WickedTheme.Parse("""{ "name": "Plain", "type": "dark", "colors": { "editor.background": "#101010", "foreground": "#EEEEEE", "wicked.Brush.Ground": "#050505", "wicked.Brush.Surface": "#181818", "wicked.Brush.Success": "#00AA00", "wicked.Brush.Warning": "#AAAA00", "wicked.Brush.Danger": "#AA0000" } }""").Tokens(floor);
        Assert.All(new[] { "Brush.TitleBar", "Brush.Rail", "Brush.StatusBar" }, t => Assert.Equal(0xFF050505u, plain[t]));
        Assert.All(new[] { "Brush.SideBar", "Brush.Panel", "Brush.Assistant", "Brush.Tabs" }, t => Assert.Equal(0xFF181818u, plain[t]));
        Assert.Equal(0xFF101010u, plain["Brush.Tab.Active"]);
        Assert.Equal(0xFFEEEEEEu, plain["Brush.TitleBar.Text"]);
        Assert.DoesNotContain(0xFFABCDEFu, WickedTheme.PartTokens.Select(t => plain[t]));
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AnImportedThemeColorsEachPartOfTheRealWindow()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.txt"), "a");
        Directory.CreateDirectory(Path.Combine(profile.Paths.Config, "themes"));
        File.WriteAllText(Path.Combine(profile.Paths.Config, "themes", "patchwork.json"), Patchwork);
        await Ui.Run(() =>
        {
            var (window, shell) = WorkbenchWindowTests.OpenWorkbench(profile, root);
            try
            {
                var start = shell.StartAsync();
                Assert.True(Ui.PumpUntil(() => start.IsCompleted, 10));
                WorkbenchWindowTests.OpenByClicks(window, shell, "a.txt");
                shell.BottomPanel.IsVisible = true;
                var loaded = shell.Themes.LoadUserThemesAsync();
                Assert.True(Ui.PumpUntil(() => loaded.IsCompleted && shell.Themes.All.Any(t => t.Name == "Patchwork"), 5), "the theme was not found");
                shell.Themes.Apply(shell.Themes.Find("Patchwork"), Wicked.App.Editor.EditorServices.Ready.Result);
                Ui.Pump(0.3);

                // What is drawn, read off the controls themselves.
                uint Ground(string name) => window.GetVisualDescendants().OfType<Control>().First(c => c.Name == name) switch
                {
                    Border { Background: ISolidColorBrush b } => b.Color.ToUInt32(),
                    Panel { Background: ISolidColorBrush b } => b.Color.ToUInt32(),
                    _ => 0,
                };
                Assert.Equal(0xFF200000u, Ground("TitleBar"));
                Assert.Equal(0xFF002000u, Ground("RailGround"));
                Assert.Equal(0xFF000020u, Ground("StatusGround"));
                Assert.Equal(0xFF202000u, Ground("SidePanel"));
                Assert.Equal(0xFF200020u, Ground("PanelArea"));
                Assert.Equal(0xFF202000u, Ground("Assistant"));
                var strip = window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("tabstrip") && b.IsEffectivelyVisible);
                Assert.Equal(0xFF002020u, ((ISolidColorBrush)strip.Background!).Color.ToUInt32());
                var tab = window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("tab") && b.Classes.Contains("active") && b.IsEffectivelyVisible);
                Assert.Equal(0xFF303030u, ((ISolidColorBrush)tab.Background!).Color.ToUInt32());
                var rail = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "RailSearch");
                Assert.Equal(0xFF559955u, ((ISolidColorBrush)rail.Foreground!).Color.ToUInt32());
                // The selected file in the Explorer, and a main button.
                Assert.Equal(0xFF400040u, ((ISolidColorBrush)Application.Current!.FindResource("Brush.List.Selected")!).Color.ToUInt32());
                var primary = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("primary") && b.IsEffectivelyVisible);
                if (primary is not null) Assert.Equal(0xFF004080u, ((ISolidColorBrush)primary.Background!).Color.ToUInt32());
                // The toolkit's own controls draw from its palette, which now holds this theme's colors, and its menus from theirs.
                var app = Application.Current!;
                Assert.True(app.TryGetResource("SystemBaseHighColor", app.ActualThemeVariant, out var ink));
                Assert.Equal(0xFFEEEEEEu, ((Color)ink!).ToUInt32());
                Assert.Equal(0xFF003030u, ((ISolidColorBrush)app.FindResource("MenuFlyoutPresenterBackground")!).Color.ToUInt32());
                Wicked.Tests.Models.ModelsUi.Shot(window, "theme-patchwork");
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

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheToolkitsOwnControlsFollowALightThemeAndADarkOne()
    {
        // A check box, a drop-down, a scroll bar: drawn from the toolkit's palette, which had one dark theme's colors
        // written into it and no light ones at all.
        using var profile = new TempProfile();
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            try
            {
                var start = shell.StartAsync();
                Assert.True(Ui.PumpUntil(() => start.IsCompleted, 10));
                var app = Application.Current!;
                uint Palette(string key) => app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is Color c ? c.ToUInt32() : 0;
                foreach (var name in new[] { "Nordic Light", "Nordic", "Paper" })
                {
                    var theme = shell.Themes.Find(name);
                    shell.Themes.Apply(theme, Wicked.App.Editor.EditorServices.Ready.Result);
                    Ui.Pump(0.2);
                    var tokens = shell.Themes.TokensOf(theme);
                    Assert.Equal(theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light, app.ActualThemeVariant);
                    Assert.Equal(tokens["Brush.Text"] | 0xFF000000, Palette("SystemBaseHighColor"));
                    Assert.Equal(tokens["Brush.Surface"] | 0xFF000000, Palette("SystemRegionColor"));
                    Assert.Equal(tokens["Brush.Accent"] | 0xFF000000, Palette("SystemAccentColor"));
                }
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

    [Trait("Tier", "Smoke")]
    [Fact]
    public async Task CtrlKCtrlTSwitchesTheWholeWindowAndEscapeTakesItBack()
    {
        using var profile = new TempProfile();
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            try
            {
                var start = shell.StartAsync();
                Assert.True(Ui.PumpUntil(() => start.IsCompleted, 30), "the window did not finish starting");
                uint Surface() => Application.Current!.TryFindResource("Brush.Surface", out var b) && b is ISolidColorBrush s ? s.Color.ToUInt32() : 0;
                Assert.Equal(0xFF2E3440u, Surface());

                shell.Commands.First(c => c.Id == "workbench.action.selectTheme").Run();
                Assert.True(shell.QuickInput.IsOpen);
                var light = shell.QuickInput.Items.ToList().FindIndex(i => i.Label == "Wicked Light");
                shell.QuickInput.Selected = light;                                      // the arrows preview it
                Assert.True(Ui.PumpUntil(() => Surface() == 0xFFF5F6F8u, 5), "no preview");
                Assert.Equal(ThemeVariant.Light, Application.Current!.ActualThemeVariant);
                shell.QuickInput.Close();                                              // Escape: back as it was
                Assert.True(Ui.PumpUntil(() => Surface() == 0xFF2E3440u, 5), "Escape did not restore");

                shell.Commands.First(c => c.Id == "workbench.action.selectTheme").Run();
                var ember = shell.QuickInput.Items.ToList().FindIndex(i => i.Label == "Ember");
                var chosen = shell.QuickInput.ChooseAsync(ember);
                Assert.True(Ui.PumpUntil(() => chosen.IsCompleted && shell.Settings.ColorTheme == "Ember", 5));
                Assert.True(Ui.PumpUntil(() => Surface() == 0xFF1A1310u, 5));
                Assert.Equal(0xFF160F0Cu, EditorServices.Ready.Result.EditorTheme.Background);
                Assert.Contains("\"workbench.colorTheme\": \"Ember\"", File.ReadAllText(profile.Paths.SettingsFile), StringComparison.Ordinal);
            }
            finally
            {
                var services = EditorServices.Ready.Result;
                shell.Themes.Apply(shell.Themes.Find("Wicked Dark"), services); // what a window no test has themed draws with
                services.Apply(new Wicked.Core.Settings.WickedSettings());
                window.Close();
            }

            return 0;
        });
    }
}
