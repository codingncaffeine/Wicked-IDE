using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wicked.Core.Catalog;
using Wicked.Core.Settings;
using Wicked.Editor.Syntax;

namespace Wicked.App.ViewModels;

/// <summary>A choice in a drop-down: the value stored in settings.json and the words shown.</summary>
public sealed record SettingChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Settings sheet: every setting has a control here (code is never required, D16), and each change applies at once
/// and is written to settings.json. When the file changes by hand the controls follow.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private bool _loading;

    public SettingsViewModel(ShellViewModel shell)
    {
        _shell = shell;
        CodeThemes = [new("", "The window theme's own"), .. SyntaxService.Themes.Select(t => new SettingChoice(t.ToString(), ShellViewModel.Friendly(t.ToString())))];
        DownloadLimits = [new("0", "Unlimited"), .. new[] { 1, 2, 5, 10, 25, 50, 100 }.Select(n => new SettingChoice(n.ToString(CultureInfo.InvariantCulture), n + " MB/s"))];
        Runtime = new RuntimeViewModel(shell.Models, shell.UpdateSettingsAsync);
        LanguageServers = new LanguageServersViewModel(shell);
        shell.Models.Applied += _ => ShowKeepFree();
        Server = new ServerViewModel(shell);
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.Settings))
            {
                Load(shell.Settings);
                ReloadRows(shell.Settings);
            }
            if (e.PropertyName == nameof(ShellViewModel.SettingsOpen) && shell.SettingsOpen)
            {
                _ = Runtime.RefreshAsync();
                _ = LanguageServers.RefreshAsync();
            }
        };
        Load(shell.Settings);
    }

    /// <summary>Raised when something outside the sheet (a footer notice) wants a section shown: "models", "runtime".</summary>
    public event Action<string>? SectionRequested;

    public void RequestSection(string section) => SectionRequested?.Invoke(section);

    public IReadOnlyList<SettingChoice> CodeThemes { get; }

    /// <summary>The window themes: the six built in and the user's (config/themes).</summary>
    public IReadOnlyList<SettingChoice> WindowThemes => [.. _shell.Themes.All.Select(t => new SettingChoice(t.Name, t.Name))];

    [ObservableProperty]
    private SettingChoice? _windowTheme;

    public IReadOnlyList<SettingChoice> TitleBarStyles { get; } = [new("custom", "Wicked's (with the command center)"), new("native", "The desktop's own")];

    public IReadOnlyList<SettingChoice> CaretStyles { get; } = [new("blink", "Blinking"), new("solid", "Steady")];

    public IReadOnlyList<SettingChoice> TerminalCursorStyles { get; } = [new("block", "Block"), new("bar", "Bar"), new("underline", "Underline")];

    [ObservableProperty]
    private SettingChoice? _titleBarStyle;

    [ObservableProperty]
    private SettingChoice? _caretStyle;

    [ObservableProperty]
    private double _terminalFontSize;

    [ObservableProperty]
    private double _terminalScrollback;

    [ObservableProperty]
    private SettingChoice? _terminalCursorStyle;

    [ObservableProperty]
    private bool _terminalCopyOnSelection;

    [ObservableProperty]
    private bool _terminalShellIntegration;

    partial void OnTitleBarStyleChanged(SettingChoice? value) => Change(s => s with { TitleBarStyle = value?.Value ?? "custom" });

    partial void OnCaretStyleChanged(SettingChoice? value) => Change(s => s with { CursorBlinking = value?.Value ?? "blink" });

    partial void OnTerminalFontSizeChanged(double value) => Change(s => s with { TerminalFontSize = Math.Round(value) });

    partial void OnTerminalScrollbackChanged(double value) => Change(s => s with { TerminalScrollback = (int)Math.Round(value) });

    partial void OnTerminalCursorStyleChanged(SettingChoice? value) => Change(s => s with { TerminalCursorStyle = value?.Value ?? "block" });

    partial void OnTerminalCopyOnSelectionChanged(bool value) => Change(s => s with { TerminalCopyOnSelection = value });

    partial void OnTerminalShellIntegrationChanged(bool value) => Change(s => s with { TerminalShellIntegration = value });

    partial void OnWindowThemeChanged(SettingChoice? value)
    {
        if (value is not null) Change(s => s with { ColorTheme = value.Value });
    }

    [RelayCommand]
    private Task ImportTheme() => _shell.Commands.First(c => c.Id == "workbench.action.importTheme").Run();

    /// <summary>Settings → Runtime: the engine, its devices, the backend choice, updates and rollback.</summary>
    public RuntimeViewModel Runtime { get; }

    /// <summary>Settings → Server: the API gateway, its keys, the recipes that connect other programs, start at login.</summary>
    public ServerViewModel Server { get; }

    public IReadOnlyList<SettingChoice> DownloadLimits { get; }

    /// <summary>Settings → Languages: the servers, found or installable.</summary>
    public LanguageServersViewModel LanguageServers { get; }

    [ObservableProperty]
    private bool _languageServersOn;

    [ObservableProperty]
    private bool _formatOnSave;

    [ObservableProperty]
    private bool _quickSuggestions;

    [ObservableProperty]
    private bool _parameterHints;

    [ObservableProperty]
    private bool _hover;

    [ObservableProperty]
    private SettingChoice? _inlayHints;

    [ObservableProperty]
    private bool _semanticHighlighting;

    [ObservableProperty]
    private bool _occurrencesHighlight;

    // ── Debugging ──

    [ObservableProperty]
    private bool _debugInlineValues;

    [ObservableProperty]
    private SettingChoice? _openDebug;

    public IReadOnlyList<SettingChoice> OpenDebugModes { get; } =
    [
        new("neverOpen", "Never"),
        new("openOnSessionStart", "When a session starts"),
        new("openOnFirstSessionStart", "When the first session starts"),
        new("openOnDebugBreak", "When the program stops"),
    ];

    partial void OnDebugInlineValuesChanged(bool value) => Change(s => s with { DebugInlineValues = value });

    partial void OnOpenDebugChanged(SettingChoice? value) => Change(s => s with { DebugOpenDebug = value?.Value ?? "openOnFirstSessionStart" });

    partial void OnLanguageServersOnChanged(bool value) => Change(s => s with { LanguageServers = value });

    partial void OnFormatOnSaveChanged(bool value) => Change(s => s with { FormatOnSave = value });

    partial void OnQuickSuggestionsChanged(bool value) => Change(s => s with { QuickSuggestions = value });

    partial void OnParameterHintsChanged(bool value) => Change(s => s with { ParameterHints = value });

    partial void OnHoverChanged(bool value) => Change(s => s with { Hover = value });

    partial void OnInlayHintsChanged(SettingChoice? value) => Change(s => s with { InlayHints = value?.Value ?? "on" });

    partial void OnSemanticHighlightingChanged(bool value) => Change(s => s with { SemanticHighlighting = value });

    partial void OnOccurrencesHighlightChanged(bool value) => Change(s => s with { OccurrencesHighlight = value });

    /// <summary>Asks the user for a folder (set by the sheet, which owns the window's storage provider); null when they decline.</summary>
    public Func<Task<string?>>? FolderPicker { get; set; }

    public IReadOnlyList<SettingChoice> AutoSaveModes { get; } =
    [
        new("off", "Off"),
        new("afterDelay", "After a delay"),
        new("onFocusChange", "When the editor loses focus"),
        new("onWindowChange", "When the window loses focus"),
    ];

    [ObservableProperty]
    private double _fontSize;

    [ObservableProperty]
    private double _lineHeight;

    [ObservableProperty]
    private bool _ligatures;

    [ObservableProperty]
    private double _tabSize;

    [ObservableProperty]
    private bool _insertSpaces;

    [ObservableProperty]
    private bool _autoClosingBrackets;

    [ObservableProperty]
    private SettingChoice? _codeTheme;

    [ObservableProperty]
    private SettingChoice? _autoSave;

    [ObservableProperty]
    private double _autoSaveDelay;

    [ObservableProperty]
    private bool _trimTrailingWhitespace;

    [ObservableProperty]
    private bool _insertFinalNewline;

    [ObservableProperty]
    private bool _restoreSession;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StoreLocationText), nameof(UsesDefaultStore))]
    private string _storeLocation = "";

    [ObservableProperty]
    private string _huggingFaceToken = "";

    [ObservableProperty]
    private bool _showToken;

    [ObservableProperty]
    private SettingChoice? _downloadLimit;

    [ObservableProperty]
    private bool _checkForUpdates;

    [ObservableProperty]
    private SettingChoice? _updatePolicy;

    [ObservableProperty]
    private string _updateStatus = "";

    [ObservableProperty]
    private bool _checkingUpdates;

    /// <summary>What a model without a setting of its own does about a newer upload.</summary>
    public IReadOnlyList<SettingChoice> UpdatePolicies { get; } =
    [
        new("notify", "Tell me, and wait"),
        new("auto", "Update automatically (the old files stay until the new ones work)"),
        new("pin", "Never look"),
    ];

    public bool UsesDefaultStore => StoreLocation.Length == 0;

    /// <summary>Where new models go, in words: the folder, or the default one named.</summary>
    public string StoreLocationText => StoreLocation.Length > 0 ? StoreLocation : $"{Path.Combine(_shell.Paths.Data, "models")}  (default)";

    private void Load(WickedSettings s)
    {
        _loading = true;
        FontSize = s.FontSize;
        LineHeight = s.LineHeight;
        Ligatures = s.FontLigatures;
        TabSize = s.TabSize;
        InsertSpaces = s.InsertSpaces;
        AutoClosingBrackets = s.AutoClosingBrackets;
        TitleBarStyle = TitleBarStyles.FirstOrDefault(c => c.Value == s.TitleBarStyle) ?? TitleBarStyles[0];
        CaretStyle = CaretStyles.FirstOrDefault(c => c.Value == s.CursorBlinking) ?? CaretStyles[0];
        TerminalFontSize = s.TerminalFontSize;
        TerminalScrollback = s.TerminalScrollback;
        TerminalCursorStyle = TerminalCursorStyles.FirstOrDefault(c => c.Value == s.TerminalCursorStyle) ?? TerminalCursorStyles[0];
        TerminalCopyOnSelection = s.TerminalCopyOnSelection;
        TerminalShellIntegration = s.TerminalShellIntegration;
        OnPropertyChanged(nameof(WindowThemes));
        WindowTheme = WindowThemes.FirstOrDefault(t => string.Equals(t.Value, s.ColorTheme, StringComparison.OrdinalIgnoreCase)) ?? WindowThemes.FirstOrDefault();
        CodeTheme = CodeThemes.FirstOrDefault(c => string.Equals(c.Value, s.CodeColorTheme, StringComparison.OrdinalIgnoreCase)) ?? CodeThemes[0];
        AutoSave = AutoSaveModes.FirstOrDefault(c => c.Value == s.AutoSave) ?? AutoSaveModes[0];
        AutoSaveDelay = s.AutoSaveDelay;
        TrimTrailingWhitespace = s.TrimTrailingWhitespace;
        InsertFinalNewline = s.InsertFinalNewline;
        RestoreSession = s.RestoreSession;
        StoreLocation = s.StoreLocation;
        HuggingFaceToken = s.HuggingFaceToken;
        var limit = s.DownloadLimit.ToString("0.##", CultureInfo.InvariantCulture);
        DownloadLimit = DownloadLimits.FirstOrDefault(c => c.Value == limit) ?? new SettingChoice(limit, limit + " MB/s");
        ShowKeepFree();
        CheckForUpdates = s.CheckForUpdates;
        UpdatePolicy = UpdatePolicies.FirstOrDefault(c => c.Value == s.UpdatePolicy) ?? UpdatePolicies[0];
        Runtime.Load(s);
        LanguageServersOn = s.LanguageServers;
        FormatOnSave = s.FormatOnSave;
        QuickSuggestions = s.QuickSuggestions;
        ParameterHints = s.ParameterHints;
        Hover = s.Hover;
        InlayHints = LanguageServers.InlayModes.FirstOrDefault(c => c.Value == s.InlayHints) ?? LanguageServers.InlayModes[0];
        SemanticHighlighting = s.SemanticHighlighting;
        OccurrencesHighlight = s.OccurrencesHighlight;
        Server.Load(s);
        DebugInlineValues = s.DebugInlineValues;
        OpenDebug = OpenDebugModes.FirstOrDefault(c => c.Value == s.DebugOpenDebug) ?? OpenDebugModes[2];
        _loading = false;
    }

    // Each control's change, straight into the settings.
    partial void OnFontSizeChanged(double value) => Change(s => s with { FontSize = Math.Round(value) });

    partial void OnLineHeightChanged(double value) => Change(s => s with { LineHeight = Math.Round(value, 1) });

    partial void OnLigaturesChanged(bool value) => Change(s => s with { FontLigatures = value });

    partial void OnTabSizeChanged(double value) => Change(s => s with { TabSize = (int)Math.Round(value) });

    partial void OnInsertSpacesChanged(bool value) => Change(s => s with { InsertSpaces = value });

    partial void OnAutoClosingBracketsChanged(bool value) => Change(s => s with { AutoClosingBrackets = value });

    partial void OnCodeThemeChanged(SettingChoice? value) => Change(s => s with { CodeColorTheme = value?.Value ?? "" });

    partial void OnAutoSaveChanged(SettingChoice? value) => Change(s => s with { AutoSave = value?.Value ?? "off" });

    partial void OnAutoSaveDelayChanged(double value) => Change(s => s with { AutoSaveDelay = (int)Math.Round(value) });

    partial void OnTrimTrailingWhitespaceChanged(bool value) => Change(s => s with { TrimTrailingWhitespace = value });

    partial void OnInsertFinalNewlineChanged(bool value) => Change(s => s with { InsertFinalNewline = value });

    partial void OnRestoreSessionChanged(bool value) => Change(s => s with { RestoreSession = value });

    partial void OnStoreLocationChanged(string value) => Change(s => s with { StoreLocation = value });

    partial void OnDownloadLimitChanged(SettingChoice? value) =>
        Change(s => s with { DownloadLimit = double.TryParse(value?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mb) ? mb : 0 });

    // ── Video memory kept free ──

    private long CardBytes => _shell.Models.Services.State.Hardware?.PrimaryGpu?.VramTotal ?? 0;

    /// <summary>The setting is shown on a PC with a graphics card of its own; without one there is nothing to keep free.</summary>
    [ObservableProperty]
    private bool _hasCard;

    /// <summary>"Recommended (2.7 GB on this card)".</summary>
    [ObservableProperty]
    private string _keepFreeRecommendedText = "Recommended";

    [ObservableProperty]
    private bool _keepFreeRecommended = true;

    [ObservableProperty]
    private decimal? _keepFreeAmount;

    /// <summary>What the amount means, or why it cannot be used.</summary>
    [ObservableProperty]
    private string _keepFreeNote = "";

    [ObservableProperty]
    private bool _keepFreeRefused;

    private void ShowKeepFree()
    {
        var loading = _loading;
        _loading = true;
        try
        {
            var card = CardBytes;
            var chosen = _shell.Settings.KeepFreeGb;
            HasCard = card > 0;
            var recommended = SpareVideoMemory.Recommended(card);
            KeepFreeRecommendedText = $"Recommended ({SpareVideoMemory.Gb(recommended)} GB on this card)";
            KeepFreeRecommended = chosen is null;
            KeepFreeAmount = chosen is { } gb ? (decimal)gb : Math.Round((decimal)recommended / (1L << 30), 1);
            DescribeKeepFree(card, chosen, typed: false);
        }
        finally
        {
            _loading = loading;
        }
    }

    private void DescribeKeepFree(long card, double? gb, bool typed)
    {
        var refusal = card > 0 && gb is { } amount ? SpareVideoMemory.Refusal(card, amount) : null;
        KeepFreeRefused = refusal is not null;
        var recommended = SpareVideoMemory.Recommended(card);
        KeepFreeNote = refusal is not null ? $"{refusal} {(typed ? "The amount was not changed." : "The recommended amount is used instead.")}"
            : gb is { } less && less * (1L << 30) < recommended * 0.95 ? "Less than recommended: models get more room, but the desktop can stutter and a model can fail to load when other programs need the card."
            : gb is { } more && more * (1L << 30) > recommended * 1.05 ? "More than recommended: other programs get more room, but models remember less of a chat or answer more slowly."
            : "Left for the desktop and other programs once a model is loaded.";
    }

    partial void OnKeepFreeRecommendedChanged(bool value)
    {
        if (_loading) return;
        Change(s => s with { KeepFreeGb = value ? null : (double?)KeepFreeAmount });
    }

    partial void OnKeepFreeAmountChanged(decimal? value)
    {
        if (_loading || value is not { } gb) return;
        DescribeKeepFree(CardBytes, (double)gb, typed: true);
        // An amount the card cannot give is not kept; the note says why.
        if (!KeepFreeRefused) Change(s => s with { KeepFreeGb = (double)gb });
    }

    partial void OnCheckForUpdatesChanged(bool value) => Change(s => s with { CheckForUpdates = value });

    partial void OnUpdatePolicyChanged(SettingChoice? value) => Change(s => s with { UpdatePolicy = value?.Value ?? "notify" });

    [RelayCommand]
    private async Task CheckUpdatesNow()
    {
        CheckingUpdates = true;
        UpdateStatus = "Checking…";
        try
        {
            UpdateStatus = await _shell.Models.CheckNowAsync();
        }
        finally
        {
            CheckingUpdates = false;
        }
    }

    private CancellationTokenSource? _tokenDelay;

    // A token is typed or pasted in one go: written to settings.json a moment after the last keystroke, not once per key.
    partial void OnHuggingFaceTokenChanged(string value)
    {
        if (_loading) return;
        _tokenDelay?.Cancel();
        var delay = _tokenDelay = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromMilliseconds(400), delay.Token).ContinueWith(
            _ => Dispatcher.UIThread.Post(() => Change(s => s with { HuggingFaceToken = value.Trim() })),
            CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    [RelayCommand]
    private async Task ChooseStore()
    {
        if (FolderPicker is null) return;
        if (await FolderPicker() is { Length: > 0 } folder) StoreLocation = folder;
    }

    [RelayCommand]
    private void UseDefaultStore() => StoreLocation = "";

    private void Change(Func<WickedSettings, WickedSettings> change)
    {
        if (!_loading) _ = _shell.UpdateSettingsAsync(change);
    }

    [RelayCommand]
    private Task OpenJson()
    {
        _shell.SettingsOpen = false;
        var command = _shell.Commands.First(c => c.Id == "workbench.action.openSettingsJson");
        return command.Run();
    }
}
