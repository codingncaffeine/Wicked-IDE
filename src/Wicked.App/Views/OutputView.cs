using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Wicked.App.Editor;
using Wicked.App.Shell;
using Wicked.Core.Terminal;
using Wicked.Editor.Features;

namespace Wicked.App.Views;

/// <summary>
/// The Output panel: a channel picker and Clear, over a read-only editor showing the channel (so its text can be searched,
/// selected and copied like any file's). One editor per channel, made when the channel is first shown. A file reference
/// or an address in the text is a link: underlined under the pointer, followed with Ctrl+click, as in the terminal.
/// </summary>
public sealed class OutputView : DockPanel
{
    private readonly OutputLog _log;
    private readonly Func<Wicked.Core.Settings.WickedSettings> _settings;
    private readonly Action<TerminalLink>? _follow;
    private readonly Dictionary<OutputChannel, CodeEditor> _editors = [];
    private readonly ContentControl _host = new();
    private readonly ComboBox _picker;

    /// <summary>The panel over <paramref name="log"/>'s channels; <paramref name="follow"/> opens what a link in the text points at (a file at its line, an address).</summary>
    public OutputView(OutputLog log, Func<Wicked.Core.Settings.WickedSettings> settings, Action<TerminalLink>? follow = null)
    {
        _log = log;
        _settings = settings;
        _follow = follow;
        _picker = new ComboBox
        {
            Name = "OutputChannel",
            MinWidth = 200,
            ItemsSource = log.Channels,
            ItemTemplate = new FuncDataTemplate<OutputChannel>((c, _) => new TextBlock { Text = c?.Name }),
            PlaceholderText = "No output yet",
        };
        _picker.SelectionChanged += (_, _) =>
        {
            if (_picker.SelectedItem is OutputChannel c) log.Shown = c;
        };
        var clear = new Button { Name = "OutputClear", Content = new Icon { Data = (Avalonia.Media.Geometry)Application.Current!.FindResource("Icon.Trash2")! }, Classes = { "quiet" } };
        ToolTip.SetTip(clear, "Clear Output");
        clear.Click += (_, _) => log.Shown?.Clear();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(10, 0, 10, 4), Children = { _picker, clear } };
        SetDock(bar, Dock.Top);
        Children.Add(bar);
        Children.Add(_host);
        // A channel can be shown before it joins the list (it is added a moment later): it is chosen once it is there.
        log.Channels.CollectionChanged += (_, _) =>
        {
            if (_log.Shown is { } shown && !ReferenceEquals(_picker.SelectedItem, shown) && _log.Channels.Contains(shown)) _picker.SelectedItem = shown;
        };
        log.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OutputLog.Shown)) _ = ShowAsync();
        };
        _ = ShowAsync();
    }

    private async Task ShowAsync()
    {
        if (_log.Shown is not { } channel) return;
        _picker.SelectedItem = channel;
        if (!_editors.TryGetValue(channel, out var editor))
        {
            var services = await EditorServices.Ready;
            if (!_editors.TryGetValue(channel, out editor))
            {
                editor = new CodeEditor(services, channel.Document, null) { Name = "OutputEditor" };
                editor.ApplySettings(_settings() with { Minimap = false, WordWrap = "on" });
                if (_follow is not null) _ = new OutputLinks(editor, _follow);
                _editors[channel] = editor;
            }
        }

        _host.Content = editor;
    }
}

/// <summary>
/// The links in a channel's text: what a build prints about a file (<c>src/cart.ts(3,5)</c>, <c>main.rs:12:9</c>,
/// <c>File "x.py", line 3</c>) and addresses. The one under the pointer is underlined and shows a hand; Ctrl+click follows
/// it. A plain click still places the caret, so the text can be selected and copied.
/// </summary>
internal sealed class OutputLinks
{
    public const string Layer = "output-link";

    /// <summary>What the pointer's tip says over a link.</summary>
    public const string Tip = "Follow link (Ctrl+click)";

    // A line longer than this is a dump, not a message: nobody clicks a path in it, and reading it for links costs.
    private const int LongestLine = 4000;

    private readonly CodeEditor _editor;
    private readonly Action<TerminalLink> _follow;
    private (int Start, int End) _shown = (-1, -1);

    public OutputLinks(CodeEditor editor, Action<TerminalLink> follow)
    {
        _editor = editor;
        _follow = follow;
        editor.PointerOverText += OnPointer;
        editor.ClickPreview = OnClick;
    }

    private (int Start, int End, TerminalLink Link)? LinkAt(int offset)
    {
        var text = _editor.Document.Text;
        if (offset < 0 || offset >= text.Length) return null;
        var (line, column) = text.Position(offset);
        var words = text.Line(line);
        if (words.Length > LongestLine || LinkDetector.At(words, column) is not { } link) return null;
        var start = text.LineStart(line) + link.Start;
        return (start, start + link.Length, link);
    }

    private void OnPointer(int offset, Point at, KeyModifiers mods)
    {
        if (LinkAt(offset) is not { } found)
        {
            Clear();
            return;
        }

        if (_shown == (found.Start, found.End)) return;
        _shown = (found.Start, found.End);
        _editor.SetDecorations(Layer, DecorationSet.OfRanges([new RangeDecoration(found.Start, found.End, RangeStyle.Link)]), _editor.Document.Version);
        _editor.Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(_editor, Tip);
    }

    private void Clear()
    {
        if (_shown.Start < 0) return;
        _shown = (-1, -1);
        _editor.SetDecorations(Layer, DecorationSet.Empty, _editor.Document.Version);
        _editor.Cursor = new Cursor(StandardCursorType.Ibeam);
        ToolTip.SetTip(_editor, null);
    }

    private bool OnClick(int offset, KeyModifiers mods)
    {
        if (!mods.HasFlag(KeyModifiers.Control) || LinkAt(offset) is not { } found) return false;
        _follow(found.Link);
        return true;
    }
}
