using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Wicked.Core.Terminal;

namespace Wicked.App.Terminal;

/// <summary>One terminal: its shell, its session, and the pane that shows it.</summary>
public sealed partial class TerminalInstanceViewModel : ObservableObject, IDisposable
{
    private string _oscTitle = "";
    private string? _customName;

    internal TerminalInstanceViewModel(ShellProfile profile, string? workingDirectory)
    {
        Profile = profile;
        WorkingDirectory = workingDirectory;
        ProfileName = profile.Name;
    }

    public ShellProfile Profile { get; }

    public string ProfileName { get; }

    /// <summary>Where the shell is working: the folder it started in, then whatever it reports.</summary>
    [ObservableProperty]
    private string? _workingDirectory;

    /// <summary>The session; null until the shell has started.</summary>
    public TerminalSession? Session { get; internal set; }

    /// <summary>What shows it; null until fonts and session are ready.</summary>
    [ObservableProperty]
    private TerminalPane? _pane;

    /// <summary>Null while the shell runs.</summary>
    [ObservableProperty]
    private int? _exitCode;

    /// <summary>Set if the shell could not be started.</summary>
    [ObservableProperty]
    private string? _startError;

    /// <summary>The marks of the last prompt or command a shell with integration reported.</summary>
    [ObservableProperty]
    private CommandRecord? _lastCommand;

    /// <summary>A command is running (the shell's integration said it started and has not said it ended).</summary>
    [ObservableProperty]
    private bool _isCommandRunning;

    /// <summary>A command the shell reported finished: its record carries the exit code when the shell said.</summary>
    public event Action<CommandRecord>? CommandFinished;

    /// <summary>Progress a program reported (ConEmu OSC 9;4): state 0-4 and percent.</summary>
    [ObservableProperty]
    private int _progressState;

    [ObservableProperty]
    private int _progressValue;

    public string Title => !string.IsNullOrEmpty(_customName) ? _customName : !string.IsNullOrEmpty(_oscTitle) ? _oscTitle : ProfileName;

    /// <summary>The name the user gave it, or null.</summary>
    public string? CustomName
    {
        get => _customName;
        set
        {
            var name = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (SetProperty(ref _customName, name)) OnPropertyChanged(nameof(Title));
        }
    }

    public bool HasExited => ExitCode is not null;

    internal void SetTitle(string title)
    {
        _oscTitle = title;
        OnPropertyChanged(nameof(Title));
    }

    partial void OnExitCodeChanged(int? value) => OnPropertyChanged(nameof(HasExited));

    /// <summary>The session's events, marshaled to the UI thread.</summary>
    internal void Wire(TerminalSession session, Action<TerminalInstanceViewModel, int> exited)
    {
        session.TitleChanged += title => Dispatcher.UIThread.Post(() => SetTitle(title));
        session.WorkingDirectoryChanged += dir => Dispatcher.UIThread.Post(() => WorkingDirectory = dir);
        session.CommandStarted += _ => Dispatcher.UIThread.Post(() => IsCommandRunning = true);
        session.CommandFinished += record => Dispatcher.UIThread.Post(() =>
        {
            LastCommand = record;
            IsCommandRunning = false;
            CommandFinished?.Invoke(record);
        });
        session.PromptStarted += record => Dispatcher.UIThread.Post(() =>
        {
            LastCommand = record;
            IsCommandRunning = false;
        });
        session.ProgressChanged += (state, value) => Dispatcher.UIThread.Post(() =>
        {
            ProgressState = state;
            ProgressValue = value;
        });
        session.Exited += code => Dispatcher.UIThread.Post(() =>
        {
            ExitCode = code;
            exited(this, code);
        });
    }

    private const int FailureLines = 300;
    private const int FailureCharacters = 6000;

    /// <summary>
    /// The newest command that failed, with the end of what it printed. Null when none did, or when the shell does not
    /// mark its commands. One stopped with Ctrl+C (exit 130) did not fail.
    /// </summary>
    public async Task<FailedCommand?> LastFailureAsync()
    {
        if (Session is not { } session) return null;
        var commands = await session.GetCommandsAsync();
        var at = commands.FindLastIndex(c => c.Record is { Finished: true, ExitCode: not (null or 0 or 130) });
        if (at < 0) return null;
        var failed = commands[at];
        // Up to the next prompt; without one, as far as there is text.
        var end = at + 1 < commands.Count ? commands[at + 1].Line - 1 : failed.Line + FailureLines;
        var start = Math.Max(failed.Line, end - FailureLines);
        var text = end < start ? "" : (await session.GetTextAsync(new TerminalSelection(new(start, 0), new(end, int.MaxValue)))).TrimEnd();
        if (text.Length > FailureCharacters) text = "…" + text[^FailureCharacters..];
        return new FailedCommand(failed.Record.CommandLine ?? "", failed.Record.ExitCode!.Value, failed.Record.Directory, text);
    }

    public void Dispose()
    {
        Session?.Dispose();
        Pane?.View.Detach();
    }
}

/// <summary>A command that ended with an error: what was typed, its exit code, where it ran (when the shell said) and the end of its output.</summary>
public sealed record FailedCommand(string CommandLine, int ExitCode, string? Directory, string Output);
