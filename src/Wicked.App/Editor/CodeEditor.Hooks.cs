using Avalonia;
using Avalonia.Input;
using Wicked.Editor.Features;

namespace Wicked.App.Editor;

/// <summary>A window that answers the context keys of keybinding "when" clauses for the controls in it.</summary>
public interface IKeyContext
{
    /// <summary>A context key's value ("true", "false", a language id), or null when the key is not known.</summary>
    string? KeyContext(string key);
}

/// <summary>
/// What the editor offers the features layered on it (language servers, source control, the debugger, the assistant):
/// marks to draw, the places of text on screen, and hooks into its input that run before its own handling.
/// </summary>
public sealed partial class CodeEditor
{
    /// <summary>The editor's own context keys for "when" clauses, by VS Code's names; null for a key that is not the editor's.</summary>
    public string? KeyContext(string key) => key switch
    {
        "editorTextFocus" or "textInputFocus" or "inputFocus" => IsFocused ? "true" : "false",
        "editorFocus" => IsKeyboardFocusWithin ? "true" : "false",
        "editorHasSelection" => Document.Selections.Any(s => !s.IsEmpty) ? "true" : "false",
        "editorHasMultipleSelections" => Document.Selections.Length > 1 ? "true" : "false",
        "editorReadonly" => Document.IsReadOnly ? "true" : "false",
        "editorLangId" or "resourceLangId" => Language?.Id ?? "plaintext",
        "resourceExtname" => FilePath is null ? null : Path.GetExtension(FilePath),
        "resourceFilename" => FilePath is null ? null : Path.GetFileName(FilePath),
        "findWidgetVisible" => Find.IsOpen ? "true" : "false",
        _ => null,
    };

    /// <summary>The language features serving this editor's file, when it has a server (set by them).</summary>
    public Wicked.App.Language.LanguageFeatures? LanguageService { get; set; }

    /// <summary>A key, before the editor's own bindings: true when it was taken (an open suggestion list's arrows).</summary>
    public Func<KeyEventArgs, bool>? KeyPreview { get; set; }

    /// <summary>More features' keys, asked in order after <see cref="KeyPreview"/> (ghost text takes Tab when no list is open).</summary>
    public List<Func<KeyEventArgs, bool>> KeyPreviews { get; } = [];

    /// <summary>Text about to be typed: true when it was dealt with (a commit character accepting a suggestion).</summary>
    public Func<string, bool>? TypePreview { get; set; }

    /// <summary>Text the user just typed went in (completion and signature help listen).</summary>
    public event Action<string>? Typed;

    /// <summary>A left click in the text before the editor acts on it: true when it was taken (Ctrl+click goes to a definition).</summary>
    public Func<int, KeyModifiers, bool>? ClickPreview { get; set; }

    /// <summary>A click in the glyph margin, by line (a breakpoint toggled).</summary>
    public Action<int>? GlyphMarginClicked { get; set; }

    /// <summary>A right click in the glyph margin, by line and where (the breakpoint menu).</summary>
    public Action<int, Point>? GlyphMarginContext { get; set; }

    /// <summary>The right-click menu's items (the shell's editor menu), made each time it opens.</summary>
    public Func<IReadOnlyList<Avalonia.Controls.Control>>? ContextMenuItems { get; set; }

    /// <summary>A right click in the text, the Menu key or Shift+F10: the editor's menu at the pointer, or under the caret.</summary>
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (ContextMenuItems is not { } items) return;
        var pointed = e.TryGetPosition(this, out var at);
        if (pointed && at.X < _view.GutterWidth) return; // the margins have menus of their own
        var menu = new Avalonia.Controls.ContextMenu { ItemsSource = items(), PlacementTarget = this };
        if (pointed) menu.Placement = Avalonia.Controls.PlacementMode.Pointer;
        else
        {
            menu.Placement = Avalonia.Controls.PlacementMode.Bottom;
            menu.PlacementRect = CaretRect;
        }

        menu.Open(this);
        e.Handled = true;
    }

    /// <summary>Asked before the language hover opens for a text offset: true when another feature shows its own card there (the debugger's value), so the language one stays away.</summary>
    public Func<int, bool>? HoverTaken { get; set; }

    /// <summary>The pointer moved over the editor: the text offset under it (-1 off the text), where, and the keys held.</summary>
    public event Action<int, Point, KeyModifiers>? PointerOverText;

    /// <summary>The view scrolled (popups anchored to text close or move).</summary>
    public event Action? Scrolled;

    /// <summary>The view's scroll changed by any means (wheel, keys, thumb), seen when it is drawn: a diff's other side follows.</summary>
    public event Action? ViewScrolled;

    private float _lastScrollY = -1;

    public float ScrollY => _view.ScrollY;

    public void ScrollToY(float y)
    {
        _view.ScrollTo(_view.ScrollX, y);
        _lastScrollY = _view.ScrollY;
        InvalidateVisual();
    }

    /// <summary>The first line in view.</summary>
    public int TopLine => _view.FirstVisibleLine;

    /// <summary>
    /// Asked about a label drawn in a line that is not the document's text (its line and its words): whether it is something
    /// to click. One that is shows a hand under the pointer, and a click on it goes to <see cref="InlayClicked"/> instead
    /// of moving the caret.
    /// </summary>
    public Func<int, string, bool>? InlayIsAction { get; set; }

    /// <summary>A label that <see cref="InlayIsAction"/> said yes to was clicked.</summary>
    public event Action<int, string>? InlayClicked;

    private (int Line, string Text)? ActionInlayAt(float x, float y) =>
        InlayIsAction is { } isAction && _view.InlayAt(x, y) is { } inlay && isAction(inlay.Line, inlay.Text) ? inlay : null;

    /// <summary>Where a label drawn in a line is, in the editor's own coordinates (its middle), for a click in a test; null when it is not in sight.</summary>
    public Point? InlayCenter(int line, string text)
    {
        var y = _view.LineTop(line) + _view.LineHeight / 2;
        for (var x = (float)_view.GutterWidth; x < Bounds.Width; x += 3)
        {
            if (_view.InlayAt(x, y) is { } found && found.Line == line && found.Text == text) return new Point(x + 2, y);
        }

        return null;
    }

    /// <summary>
    /// What the highlighting takes the character at <paramref name="offset"/> for, as TextMate types its tokens: 0 code,
    /// 1 a comment, 2 a string, 3 a regular expression. 0 where the line has no highlighting (yet).
    /// </summary>
    public int TokenTypeAt(int offset)
    {
        var text = Document.Text;
        var (line, column) = text.Position(Math.Clamp(offset, 0, text.Length));
        if (_view.Syntax?[line] is not { Count: > 0 } tokens) return 0;
        var at = 0;
        for (var i = 1; i < tokens.Count && tokens.Start(i) <= column; i++) at = i;
        return tokens.TokenType(at);
    }

    /// <summary>Shows the file from <paramref name="line"/> down (where it was left), once the editor has a size.</summary>
    public void ShowAtTop(int line)
    {
        _view.ShowAtTop(line);
        InvalidateVisual();
    }

    private void NoteScroll()
    {
        if (Math.Abs(_view.ScrollY - _lastScrollY) < 0.01f) return;
        _lastScrollY = _view.ScrollY;
        // Seen while drawing: the listeners (another view following) run after the frame, not inside it.
        if (ViewScrolled is { } scrolled) Avalonia.Threading.Dispatcher.UIThread.Post(scrolled);
    }

    /// <summary>The number shown beside each line (null for none), for views whose lines are not a file's (a diff side).</summary>
    public Func<int, int?>? LineNumber
    {
        get => _view.LineNumber;
        set
        {
            _view.LineNumber = value;
            InvalidateVisual();
        }
    }

    /// <summary>Shows the glyph margin (for breakpoints) left of the line numbers.</summary>
    public bool ShowGlyphMargin
    {
        get => _view.ShowGlyphMargin;
        set
        {
            if (_view.ShowGlyphMargin == value) return;
            _view.ShowGlyphMargin = value;
            InvalidateVisual();
        }
    }

    /// <summary>Replaces one provider's marks, worked out for <paramref name="version"/> of the text (carried forward when older).</summary>
    public bool SetDecorations(string layer, DecorationSet set, long version)
    {
        var placed = _view.SetDecorations(layer, set, version);
        if (placed) InvalidateVisual();
        return placed;
    }

    public DecorationLayers Decorations => _view.Decorations;

    /// <summary>A language server's colors for names, for the text they were worked out on (null clears them).</summary>
    public void SetSemantic(Wicked.Editor.View.SemanticColors? colors)
    {
        _view.Semantic = colors;
        InvalidateVisual();
    }

    public Wicked.Editor.View.SemanticColors? Semantic => _view.Semantic;

    /// <summary>Where a text offset is drawn in the editor (its character's box), for anchoring a popup.</summary>
    public Rect RectOf(int offset)
    {
        var rope = Document.Text;
        var (line, column) = rope.Position(Math.Clamp(offset, 0, rope.Length));
        var (row, x) = _view.Place(line, column);
        var left = _view.TextLeft - _view.ScrollX + x;
        var top = row * _view.LineHeight - _view.ScrollY;
        return new Rect(left, top, Math.Max(1, _view.Fonts.CharAdvance), _view.LineHeight);
    }

    /// <summary>The primary caret's box.</summary>
    public Rect CaretRect => RectOf(Document.Primary.Active);

    /// <summary>The text offset under a point of the editor.</summary>
    public int OffsetAt(Point point) => _view.OffsetAt((float)point.X, (float)point.Y);

    public double LineHeight => _view.LineHeight;

    /// <summary>Takes a popup into the editor's logical tree (a popup outside one never opens), so it opens over the editor.</summary>
    internal void AdoptPopup(Avalonia.Controls.Primitives.Popup popup)
    {
        if (!LogicalChildren.Contains(popup)) LogicalChildren.Add(popup);
    }

    /// <summary>Selects [start, end), brings it into sight and takes the keyboard (a jump to a definition, a problem).</summary>
    public void Select(int start, int end)
    {
        Document.SetSelections([new Wicked.Editor.Model.Selection(start, end)]);
        _view.RevealCentered(start);
        RevealCaret();
    }
}
