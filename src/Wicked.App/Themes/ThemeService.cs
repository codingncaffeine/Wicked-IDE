using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using TextMateSharp.Grammars;
using Wicked.App.Editor;
using Wicked.Core;
using Wicked.Core.Themes;
using Wicked.Editor.View;

namespace Wicked.App.Themes;

/// <summary>
/// The window's themes (D16, D17): six built in, and every theme.json in the profile's config/themes (a VS Code color
/// theme copied there imports as is). Applying one replaces every token brush the views take their colors from, sets
/// the controls' light or dark look, the editor's surface and the code colors, and the terminal's palette — at once, no
/// restart. Files are read on a worker; a change to the theme in use is applied again (hot reload).
/// </summary>
public sealed class ThemeService : IDisposable
{
    // Wicked's own first (the first two are the defaults for dark and light), then the palettes people know from other
    // editors, written by tools/themes/make.py.
    private static readonly string[] BuiltinFiles =
    [
        "nordic", "nordic-light", "wicked-dark", "wicked-light", "ember", "neon", "paper", "high-contrast",
        "github-dark", "github-light", "one-dark", "dracula", "monokai", "ayu-dark", "ayu-mirage", "ayu-light", "tokyo-night", "tokyo-night-storm",
        "catppuccin-mocha", "catppuccin-latte", "night-owl", "solarized-dark", "solarized-light", "gruvbox-dark", "gruvbox-light", "rose-pine", "rose-pine-dawn",
    ];

    private readonly string _folder;
    private readonly Dictionary<string, uint> _base;
    private FileSystemWatcher? _watcher;
    private List<WickedTheme> _user = [];

    public ThemeService(WickedPaths paths)
    {
        _folder = Path.Combine(paths.Config, "themes");
        Builtins = [.. BuiltinFiles.Select(ReadBuiltin)];
        // What Tokens.axaml defines: the floor every theme stands on (the terminal's palette, a key a theme forgets).
        _base = Application.Current?.Resources is { } resources ? ReadTokens(resources) : [];
    }

    public IReadOnlyList<WickedTheme> Builtins { get; }

    public IReadOnlyList<WickedTheme> All => [.. Builtins, .. _user];

    public WickedTheme Current { get; private set; } = null!;

    /// <summary>A theme was applied (the terminal and anything drawn from the tokens follow).</summary>
    public event Action<WickedTheme>? Applied;

    /// <summary>Where user themes live (Import copies there).</summary>
    public string Folder => _folder;

    private static WickedTheme ReadBuiltin(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Wicked.App.Themes.Builtin.{name}.json")
            ?? throw new InvalidOperationException($"The built-in theme {name} is missing");
        using var reader = new StreamReader(stream);
        return WickedTheme.Parse(reader.ReadToEnd());
    }

    private static Dictionary<string, uint> ReadTokens(IResourceDictionary resources)
    {
        var tokens = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var dictionary in resources.MergedDictionaries.OfType<IResourceDictionary>().Prepend(resources))
        {
            foreach (var (key, value) in dictionary)
            {
                if (key is string name && name.StartsWith("Brush.", StringComparison.Ordinal) && value is ISolidColorBrush brush) tokens[name] = brush.Color.ToUInt32();
            }
        }

        return tokens;
    }

    /// <summary>Theme files from elsewhere, with the name to show (extensions' contributions), read with the user's own.</summary>
    public Func<IReadOnlyList<(string Path, string? Label)>>? ExtraFiles { get; set; }

    /// <summary>The user's themes, read again (on a worker); a file that does not parse is skipped with a warning.</summary>
    public async Task LoadUserThemesAsync()
    {
        var folder = _folder;
        var extra = ExtraFiles?.Invoke() ?? [];
        _user = await Task.Run(() =>
        {
            var list = new List<WickedTheme>();
            var files = (Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.Ordinal).Select(f => (Path: f, Label: (string?)null)) : [])
                .Concat(extra);
            foreach (var (file, label) in files)
            {
                try
                {
                    list.Add(WickedTheme.Parse(File.ReadAllText(file), file, label));
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"Theme {Path.GetFileName(file)} could not be read: {ex.Message}");
                }
            }

            return list;
        });
    }

    public WickedTheme Find(string name) =>
        All.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) ?? Builtins[0];

    /// <summary>The built-in theme a theme of this kind falls back on for what it does not say.</summary>
    private WickedTheme FallbackFor(WickedTheme theme) => theme.Kind switch
    {
        ThemeKind.Light => Builtins[1],
        ThemeKind.HighContrast => Builtins.First(t => t.Kind == ThemeKind.HighContrast),
        _ => Builtins[0],
    };

    /// <summary>The tokens a theme gives the window, every key filled.</summary>
    public IReadOnlyDictionary<string, uint> TokensOf(WickedTheme theme)
    {
        var fallback = FallbackFor(theme);
        var floor = ReferenceEquals(fallback, theme) ? _base : fallback.Tokens(_base);
        return theme.Tokens(floor);
    }

    /// <summary>The toolkit's palette from the window's tokens, role for role as the first theme's palette was written by hand.</summary>
    private static void FillPalette(Avalonia.Themes.Fluent.ColorPaletteResources palette, IReadOnlyDictionary<string, uint> t)
    {
        static Color C(uint argb) => Color.FromUInt32(argb | 0xFF000000);
        var (ground, surface, raised, hover, pressed, text, border) = (t["Brush.Ground"], t["Brush.Surface"], t["Brush.Raised"], t["Brush.Hover"], t["Brush.Pressed"], t["Brush.Text"], t["Brush.Border"]);
        palette.Accent = C(t["Brush.Accent"]);
        palette.AltHigh = C(ground);
        palette.RegionColor = C(surface);
        palette.BaseHigh = C(text);
        palette.BaseMediumHigh = C(WickedTheme.Mix(text, surface, 0.22));
        palette.BaseMedium = C(WickedTheme.Mix(text, surface, 0.45));
        palette.BaseMediumLow = C(WickedTheme.Mix(text, surface, 0.68));
        palette.BaseLow = C(border);
        palette.ChromeAltLow = C(text);
        palette.ChromeHigh = C(WickedTheme.Mix(pressed, text, 0.1));
        palette.ChromeMedium = C(raised);
        palette.ChromeMediumLow = C(WickedTheme.Mix(surface, raised, 0.5));
        palette.ChromeLow = C(surface);
        palette.ListLow = C(raised);
        palette.ListMedium = C(hover);
        palette.ErrorText = C(t["Brush.Danger"]);
    }

    /// <summary>What marks the dictionary that holds the theme in force, among the application's merged dictionaries.</summary>
    private const string BrushesKey = "Wicked.Theme.InForce";

    /// <summary>Puts a theme in force (UI thread): the token brushes, the controls' look, the editor's colors, the code colors.</summary>
    public void Apply(WickedTheme theme, EditorServices? editor)
    {
        if (Application.Current is not { } app) return;
        var tokens = TokensOf(theme);
        // The theme's brushes go in as one dictionary, in one step. Set one by one, each of some eighty brushes made
        // every control in every window look all of its colors up again.
        var brushes = new ResourceDictionary { [BrushesKey] = theme.Name };
        foreach (var (key, color) in tokens) brushes[key] = new SolidColorBrush(Color.FromUInt32(color));
        // The band over an area's head: black over a light color grays it sooner than a dark one.
        brushes["Shade.Header"] = new SolidColorBrush(Color.FromUInt32(theme.IsDark ? 0x1F000000u : 0x0D000000u));
        // Menus are the toolkit's too, and have a color of their own in a theme.
        brushes["MenuFlyoutPresenterBackground"] = new SolidColorBrush(Color.FromUInt32(tokens["Brush.Menu"] | 0xFF000000));
        brushes["MenuFlyoutPresenterBorderBrush"] = new SolidColorBrush(Color.FromUInt32(tokens["Brush.Border"] | 0xFF000000));
        brushes["MenuFlyoutItemForeground"] = new SolidColorBrush(Color.FromUInt32(tokens["Brush.Menu.Text"] | 0xFF000000));
        // Last among the merged dictionaries, so it is found before the tokens the app starts with.
        var merged = app.Resources.MergedDictionaries;
        var before = merged.OfType<ResourceDictionary>().FirstOrDefault(d => d.ContainsKey(BrushesKey));
        if (before is not null && merged.IndexOf(before) is var at and >= 0) merged[at] = brushes;
        else merged.Add(brushes);
        app.RequestedThemeVariant = theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        // The controls the toolkit draws by itself (menus, drop-downs, check boxes, scroll bars, a text box with no class)
        // take their colors from the toolkit's palette: it is filled from the theme, or they would keep one theme's colors
        // under every other.
        if (app.Styles.OfType<Avalonia.Themes.Fluent.FluentTheme>().FirstOrDefault() is { } fluent)
        {
            if (!fluent.Palettes.TryGetValue(app.RequestedThemeVariant, out var palette)) fluent.Palettes[app.RequestedThemeVariant] = palette = new Avalonia.Themes.Fluent.ColorPaletteResources();
            FillPalette(palette, tokens);
        }

        if (editor is not null)
        {
            editor.EditorTheme = (theme.IsDark ? EditorTheme.WickedDark : EditorTheme.Light).WithPalette(theme.Colors);
            editor.WindowCodeTheme = Enum.TryParse<ThemeName>(theme.CodeTheme, ignoreCase: true, out var named) ? named : theme.IsDark ? ThemeName.DarkPlus : ThemeName.LightPlus;
            // The code colors start from a rule with no scope, which sets the color of every token no later rule names. Most
            // themes leave it to "editor.foreground"; without it such tokens (a parameter, a field being declared) drew black.
            var ink = WickedTheme.Hex(editor.EditorTheme.Foreground | 0xFF000000);
            editor.WindowCodeThemeJson = theme.TokenColorsJson is { } code
                ? "{\"name\":" + System.Text.Json.JsonSerializer.Serialize(theme.Name) + ",\"tokenColors\":[{\"settings\":{\"foreground\":\"" + ink + "\"}}," + code.Trim()[1..] + "}"
                : null;
        }

        Current = theme;
        Applied?.Invoke(theme);
    }

    /// <summary>Watches config/themes: a theme file saved is read again, and re-applied when it is the one in use.</summary>
    public void Watch(Action changed)
    {
        _watcher?.Dispose();
        try
        {
            Directory.CreateDirectory(_folder);
            _watcher = new FileSystemWatcher(_folder, "*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            FileSystemEventHandler handler = (_, _) => Dispatcher.UIThread.Post(changed, DispatcherPriority.Background);
            _watcher.Changed += handler;
            _watcher.Created += handler;
            _watcher.Deleted += handler;
            _watcher.Renamed += (_, e) => handler(this, e);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn($"Cannot watch the themes folder: {ex.Message}");
        }
    }

    /// <summary>Import: a VS Code color theme (or a Wicked one) copied into config/themes; its name, once read.</summary>
    public async Task<string?> ImportAsync(string file)
    {
        // A Firefox or Chrome theme (its manifest, or the .xpi, .crx or .zip it comes in) is turned into a theme file first.
        if (BrowserTheme.IsBrowserThemeFile(file) && await Task.Run(() => BrowserTheme.ReadManifest(file)) is { } browser)
        {
            var (json, problem) = BrowserTheme.Convert(browser.Manifest, browser.Messages);
            if (json is null) throw new IOException(problem);
            var made = WickedTheme.Parse(json);
            Directory.CreateDirectory(_folder);
            var slug = new string([.. made.Name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]).Trim('-');
            var path = Path.Combine(_folder, (slug.Length > 0 ? slug : "browser-theme") + ".json");
            await Wicked.Core.Files.TextFile.WriteAsync(path, json, Wicked.Core.Files.FileEncoding.Utf8, CancellationToken.None);
            await LoadUserThemesAsync();
            return made.Name;
        }

        if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new IOException("It is not a VS Code theme (.json) or a Firefox or Chrome theme (manifest.json, .xpi, .crx, .zip).");
        var text = await File.ReadAllTextAsync(file);
        var theme = WickedTheme.Parse(text, file);
        Directory.CreateDirectory(_folder);
        var target = Path.Combine(_folder, Path.GetFileName(file));
        await Wicked.Core.Files.TextFile.WriteAsync(target, text, Wicked.Core.Files.FileEncoding.Utf8, CancellationToken.None);
        await LoadUserThemesAsync();
        return theme.Name;
    }

    public void Dispose() => _watcher?.Dispose();
}
