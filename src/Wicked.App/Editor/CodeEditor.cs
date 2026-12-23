using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Threading;
using Wicked.Editor.Features;
using Wicked.Editor.Model;
using Wicked.Editor.Syntax;
using Wicked.Editor.View;

namespace Wicked.App.Editor;

/// <summary>
/// The code editor control. It takes input and hands each keystroke to the editing commands (microseconds on the UI
/// thread), asks its <see cref="TextView"/> for the frame to show (lookups only), and draws that frame on the render
/// thread. Highlighting and text shaping happen on their own threads and arrive as posted redraws.
/// </summary>
public sealed partial class CodeEditor : Control
{
    private static readonly TimeSpan Blink = TimeSpan.FromMilliseconds(530);
    private static (string Text, bool WholeLines) _lastCopy;

    private readonly EditorServices _services;
    private readonly TextView _view;
    private readonly SyntaxSession _syntax;
    private readonly DispatcherTimer _blink;
    private readonly EditorIme _ime;
    private int _redrawPosted;
    private Drag _drag;
    private float _dragGrab;
    private int _dragAnchor;
    private (int Line, int Column) _boxAnchor;

    private enum Drag
    {
        None,
        Text,
        Lines,
        Box,
        VerticalThumb,
        HorizontalThumb,
        Minimap,
    }

    public CodeEditor(EditorServices services, Document document, LanguageInfo? language)
    {
        _services = services;
        Document = document;
        Language = language;
        _view = new TextView(document, services.Layout, language?.Options ?? EditOptions.Default);
        _ime = new EditorIme(this);
        Find = new FindViewModel(this);
        _view.Folds = FoldState.None(document.Text.LineCount);
        // A long document is wrapped on a worker; the rows come back to the UI thread and the editor draws again.
        _view.WrapWorker = (compute, done) => Task.Run(compute).ContinueWith(task =>
        {
            if (task.IsCompletedSuccessfully) Dispatcher.UIThread.Post(() =>
            {
                done(task.Result);
                InvalidateVisual();
            });
            else Wicked.Core.Log.Warn($"Word wrap failed: {task.Exception?.GetBaseException().Message}");
        }, TaskScheduler.Default);
        _features = new FeatureWorker(snapshot => Dispatcher.UIThread.Post(() =>
        {
            if (snapshot.Version < (_view.Features?.Version ?? -1)) return;
            _view.Features = snapshot;
            // Folded ranges follow the ranges as worked out again (a fold whose range is gone opens).
            if (snapshot.Version == Document.Version && _view.Folds.LineCount == snapshot.LineCount) _view.Folds = _view.Folds.Rebind(snapshot.Folding);
            InvalidateVisual();
        }, DispatcherPriority.Render))
        {
            Markers = FoldingMarkers.For(language),
        };
        OnChanged(change => _view.Folds = _view.Folds.Map(change));
        OnChanged(OnSnippetEdit);
        TrackCursorHistory();
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);

        _syntax = services.Syntax.Open(document.Text, document.Version, language, snapshot => Dispatcher.UIThread.Post(() =>
        {
            // A new color theme highlights the same version again with the same lines: its color table is what is new.
            var recolored = snapshot.Version >= (_view.Syntax?.Version ?? -1) && !ReferenceEquals(snapshot.Colors, _view.Syntax?.Colors);
            if (snapshot.Version > (_view.Syntax?.Version ?? -1) || snapshot.ValidLines != _view.Syntax?.ValidLines || recolored) _view.Syntax = snapshot;
            // Strings and comments known: brackets inside them stop counting.
            if (snapshot.ValidLines == document.Text.LineCount && snapshot.Version == document.Version) RequestFeatures();
            InvalidateVisual();
        }, DispatcherPriority.Render));
        OnChanged(_syntax.Edit);
        OnChanged(_ => RequestFeatures());
        RequestFeatures();
        services.Layout.Ready += OnLinesReady;

        _blink = new DispatcherTimer { Interval = Blink };
        _blink.Tick += (_, _) =>
        {
            _view.CaretsVisible = !_view.CaretsVisible;
            InvalidateVisual();
        };

        GotFocus += (_, _) =>
        {
            _view.Focused = true;
            RestartBlink();
            InvalidateVisual();
        };
        LostFocus += (_, _) =>
        {
            _view.Focused = false;
            _blink.Stop();
            InvalidateVisual();
        };
        AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = _ime);
        AddHandler(ContextRequestedEvent, OnContextRequested);

        // Highlighting serves the editors in sight first; a tab in the background waits its turn.
        AttachedToVisualTree += (_, _) => _syntax.Visible = true;
        DetachedFromVisualTree += (_, _) => _syntax.Visible = false;
    }

    public Document Document { get; }

    public LanguageInfo? Language { get; }

    public EditOptions Options => _view.Options;

    public FindViewModel Find { get; }

    /// <summary>The user's snippets; set by the tab that makes the editor.</summary>
    public SnippetLibrary? Snippets { get; init; }

    /// <summary>The file this editor shows, for the snippet variables (TM_FILENAME and kin).</summary>
    public string? FilePath { get; set; }

    /// <summary>Typing a snippet's prefix and pressing Tab expands it (VS Code's editor.tabCompletion); off by default.</summary>
    public bool TabCompletion { get; set; }

    private SnippetSession? _snippet;
    private bool _mirroring;

    /// <summary>Whether a snippet's placeholders are being filled in (Tab moves between them).</summary>
    public bool InSnippet => _snippet?.IsActive == true;

    /// <summary>
    /// Inserts a snippet at the primary caret (replacing <paramref name="replaceBefore"/> characters before it: a typed
    /// prefix), then selects its first placeholder; Tab and Shift+Tab move between them, Escape ends it.
    /// </summary>
    public void InsertSnippet(SnippetDefinition definition, int replaceBefore = 0)
    {
        var doc = Document;
        var rope = doc.Text;
        var primary = doc.Primary;
        var line = rope.LineOf(primary.Start);
        var lineText = rope.Line(line);
        var (wordStart, wordEnd) = Wicked.Editor.Model.TextNavigation.WordAt(rope, primary.Active);
        var context = new SnippetContext
        {
            FilePath = FilePath,
            SelectedText = primary.IsEmpty ? null : rope.Substring(primary.Start, primary.Length),
            CurrentLine = lineText,
            CurrentWord = wordEnd > wordStart ? rope.Substring(wordStart, wordEnd - wordStart) : null,
            LineIndex = line,
            CursorIndex = primary.Active - rope.LineStart(line),
            LineComment = Options.LineComment,
            BlockCommentStart = Options.BlockComment?.Open,
            BlockCommentEnd = Options.BlockComment?.Close,
        };
        var expanded = Wicked.Editor.Features.Snippets.Expand(definition.Body, context, Wicked.Editor.Model.TextNavigation.Indentation(lineText), Options.IndentUnit);
        var start = primary.Start - replaceBefore;
        doc.Apply([new TextChange(start, primary.End - start, expanded.Text)], [Wicked.Editor.Model.Selection.Caret(start + expanded.Text.Length)]);
        if (!expanded.HasStops)
        {
            AfterCommand();
            return;
        }

        _snippet = new SnippetSession(expanded, start);
        var (selections, primaryIndex) = _snippet.CurrentSelections();
        doc.SetSelections(selections, primaryIndex);
        AfterCommand();
    }

    /// <summary>Tab inside a snippet: the next placeholder (the last one, $0, ends it). False when no snippet is open.</summary>
    private bool SnippetStep(bool forward)
    {
        if (_snippet is not { IsActive: true } session) return false;
        if (forward) session.MoveNext();
        else session.MovePrevious();
        var (selections, primaryIndex) = session.CurrentSelections();
        Document.SetSelections(selections, primaryIndex);
        if (!session.IsActive || session.IsAtFinalStop) _snippet = null;
        return true;
    }

    /// <summary>A snippet's mirrors follow what is typed in their placeholder; an edit outside it ends the snippet.</summary>
    private void OnSnippetEdit(DocumentChange change)
    {
        if (_snippet is not { IsActive: true } session || _mirroring) return;
        var mirrors = session.OnChange(change);
        if (!session.IsActive)
        {
            _snippet = null;
            return;
        }

        if (mirrors.IsEmpty) return;
        _mirroring = true;
        try
        {
            var set = ChangeSet.Normalize(mirrors);
            var selections = Document.Selections.Select(s => s with { Anchor = ChangeSet.Map(s.Anchor, set), Active = ChangeSet.Map(s.Active, set) }).ToList();
            Document.Apply(set, selections, EditKind.Typing, Document.PrimaryIndex);
            session.OnChange(new DocumentChange(change.After, Document.Text, set, Document.Version));
        }
        finally
        {
            _mirroring = false;
        }
    }

    /// <summary>Tab with a snippet's prefix before the caret: expands it, when tab completion is on.</summary>
    private bool TryTabCompletion()
    {
        if (!TabCompletion || Snippets is null || Document.Selections.Length != 1 || !Document.Primary.IsEmpty) return false;
        var rope = Document.Text;
        var caret = Document.Primary.Active;
        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(rope[start - 1])) start--;
        if (start == caret) return false;
        var typed = rope.Substring(start, caret - start);
        var match = Wicked.Editor.Features.Snippets.Find(Snippets.For(Language?.Id), typed, Language?.Id).FirstOrDefault(m => m.Prefix == typed);
        if (match.Snippet is null) return false;
        InsertSnippet(match.Snippet, typed.Length);
        return true;
    }

    /// <summary>The project's .editorconfig for this file; set before the first settings are applied.</summary>
    public EditorConfigProperties EditorConfig { get; init; } = EditorConfigProperties.Empty;

    private readonly FeatureWorker _features;

    /// <summary>Up/Down by the lines shown: a folded range counts as its first line.</summary>
    internal int StepLines(int line, int count) => _view.DocumentOf(_view.VisualOf(line) + count);

    /// <summary>Ctrl+Shift+[: folds the innermost range at the caret.</summary>
    public void Fold()
    {
        if (_view.Features?.Folding is not { } ranges) return;
        _view.Folds = _view.Folds.FoldAt(ranges, Document.Text.LineOf(Document.Primary.Active));
        MoveCaretOutOfFolds();
    }

    /// <summary>Ctrl+Shift+]: opens the folds at the caret.</summary>
    public void Unfold()
    {
        _view.Folds = _view.Folds.UnfoldAt(Document.Text.LineOf(Document.Primary.Active));
        InvalidateVisual();
    }

    public void FoldAll()
    {
        if (_view.Features?.Folding is not { } ranges) return;
        _view.Folds = _view.Folds.CollapseAll(ranges);
        MoveCaretOutOfFolds();
    }

    public void UnfoldAll()
    {
        _view.Folds = _view.Folds.ExpandAll();
        InvalidateVisual();
    }

    /// <summary>
    /// Ctrl+Shift+\: every caret jumps to its bracket's partner (or the end of the pair it is in). Uses the bracket index the
    /// feature worker keeps for this version; when that is behind the text, one is built on a worker and used if nothing changed.
    /// </summary>
    public void JumpToBracket()
    {
        if (_view.Features is { } features && features.Version == Document.Version)
        {
            JumpWith(features.Brackets);
            return;
        }

        var (text, version, syntax, pairs) = (Document.Text, Document.Version, _view.Syntax, _view.Options.Pairs);
        _ = Task.Run(() => BracketIndex.Build(text, version, syntax, pairs)).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) Dispatcher.UIThread.Post(() =>
            {
                if (Document.Version == version) JumpWith(t.Result);
            });
        }, TaskScheduler.Default);
    }

    // ── Expand / Shrink Selection (Shift+Alt+Right / Left) ──

    private readonly Stack<System.Collections.Immutable.ImmutableArray<Selection>> _expansions = new();
    private System.Collections.Immutable.ImmutableArray<Selection> _expanded;

    /// <summary>Shift+Alt+Right: each selection grows to the next word, string, bracket pair, line or the whole file.</summary>
    public void ExpandSelection()
    {
        if (_view.Features is { } features && features.Version == Document.Version)
        {
            ExpandWith(features.Brackets);
            return;
        }

        var (text, version, syntax, pairs) = (Document.Text, Document.Version, _view.Syntax, _view.Options.Pairs);
        _ = Task.Run(() => BracketIndex.Build(text, version, syntax, pairs)).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) Dispatcher.UIThread.Post(() =>
            {
                if (Document.Version == version) ExpandWith(t.Result);
            });
        }, TaskScheduler.Default);
    }

    private void ExpandWith(BracketIndex brackets)
    {
        // A selection changed by anything but these two commands starts the steps afresh.
        if (_expanded.IsDefault || !_expanded.SequenceEqual(Document.Selections)) _expansions.Clear();
        var before = Document.Selections;
        var grown = before.Select(s => SmartSelect.Expand(Document.Text, brackets, s.Start, s.End) is { } r ? new Selection(r.Start, r.End) : s).ToList();
        if (grown.SequenceEqual(before)) return;
        _expansions.Push(before);
        Document.SetSelections(grown, Document.PrimaryIndex);
        _expanded = Document.Selections;
    }

    /// <summary>Shift+Alt+Left: back to the selections before the last expansion.</summary>
    public void ShrinkSelection()
    {
        if (_expanded.IsDefault || !_expanded.SequenceEqual(Document.Selections) || _expansions.Count == 0) return;
        Document.SetSelections(_expansions.Pop());
        _expanded = Document.Selections;
    }

    private void JumpWith(BracketIndex brackets)
    {
        var moved = Document.Selections.Select(s => brackets.JumpTarget(s.Active) is { } to ? Selection.Caret(to) : s).ToList();
        Document.SetSelections(moved, Document.PrimaryIndex);
    }

    // ── Undo Cursor (Ctrl+U): the selections as they were before each caret move, while the text is unchanged ──

    private readonly List<System.Collections.Immutable.ImmutableArray<Selection>> _cursorHistory = [];
    private System.Collections.Immutable.ImmutableArray<Selection> _lastSelections;
    private long _lastSelectionsVersion;
    private bool _restoringCursor;

    private void TrackCursorHistory()
    {
        _lastSelections = Document.Selections;
        _lastSelectionsVersion = Document.Version;
        OnSelectionsChanged(() =>
        {
            // Only a move over unchanged text is a cursor step (an edit's selections come with a new version).
            if (!_restoringCursor && Document.Version == _lastSelectionsVersion && !_lastSelections.SequenceEqual(Document.Selections))
            {
                _cursorHistory.Add(_lastSelections);
                if (_cursorHistory.Count > 50) _cursorHistory.RemoveAt(0);
            }

            _lastSelections = Document.Selections;
            _lastSelectionsVersion = Document.Version;
        });
        // Offsets from before an edit would point at other text, so an edit starts the history afresh.
        OnChanged(_ =>
        {
            _cursorHistory.Clear();
            _lastSelections = Document.Selections;
            _lastSelectionsVersion = Document.Version;
        });
    }

    /// <summary>Ctrl+U: the selections go back to where they were before the last caret move (VS Code's cursorUndo).</summary>
    public void UndoCursor()
    {
        if (_cursorHistory.Count == 0) return;
        var previous = _cursorHistory[^1];
        _cursorHistory.RemoveAt(_cursorHistory.Count - 1);
        _restoringCursor = true;
        try
        {
            Document.SetSelections(previous);
        }
        finally
        {
            _restoringCursor = false;
        }
    }

    /// <summary>
    /// What a click on a line's fold arrow does: a folded line opens (the fold state follows every edit at once, so this
    /// never waits); an open range folds, using ranges worked out for the text as it is now.
    /// </summary>
    private Action? FoldArrowAt(int line)
    {
        if (_view.Folds.LineCount == Document.Text.LineCount && _view.Folds.IsCollapsedHeader(line, out _))
        {
            return () =>
            {
                _view.Folds = _view.Folds.Expand(line);
                InvalidateVisual();
            };
        }

        if (_view.Features is { } features && features.Version == Document.Version && features.Folding.IndexStartingAt(line) >= 0)
        {
            return () =>
            {
                _view.Folds = _view.Folds.Toggle(features.Folding, line);
                MoveCaretOutOfFolds();
            };
        }

        return null;
    }

    /// <summary>A caret that a fold just hid goes to the fold's first line, so it stays in sight.</summary>
    private void MoveCaretOutOfFolds()
    {
        var rope = Document.Text;
        Document.SetSelections(Document.Selections.Select(s =>
        {
            var line = rope.LineOf(s.Active);
            if (!_view.IsHidden(line)) return s;
            var shown = _view.DocumentOf(_view.VisualOf(line));
            return Wicked.Editor.Model.Selection.Caret(rope.LineStart(shown) + rope.LineLength(shown));
        }).ToList(), Document.PrimaryIndex);
        AfterCommand();
    }

    private void RequestFeatures() => _features.Request(Document.Text, Document.Version, _view.Syntax, _view.Options);

    internal TextView View => _view;

    /// <summary>
    /// The editor is done with (its tab closed, or its language changed): every handler it and its parts put on the document
    /// comes off, so a document that lives on does not keep a dead editor working.
    /// </summary>
    public void Close()
    {
        foreach (var unhook in _unhook) unhook();
        _unhook.Clear();
        _view.Detach();
        Find.Detach();
        _services.Layout.Ready -= OnLinesReady;
        _syntax.Close();
        _blink.Stop();
        Closed?.Invoke();
    }

    /// <summary>Raised by <see cref="Close"/>: the language UI and the assistant let go of the document then.</summary>
    public event Action? Closed;

    private readonly List<Action> _unhook = [];

    private void OnChanged(Action<DocumentChange> handler)
    {
        Document.Changed += handler;
        _unhook.Add(() => Document.Changed -= handler);
    }

    private void OnSelectionsChanged(Action handler)
    {
        Document.SelectionsChanged += handler;
        _unhook.Add(() => Document.SelectionsChanged -= handler);
    }

    // ── Drawing ──────────────────────────────────────────────────────────────────────────────────

    public override void Render(DrawingContext context)
    {
        var frame = _view.BuildFrame();
        NoteScroll();
        _syntax.SetViewport(_view.FirstVisibleLine, _view.LastVisibleLine);
        context.Custom(new EditorDrawOperation(new Rect(Bounds.Size), frame));
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _view.Resize((float)e.NewSize.Width, (float)e.NewSize.Height);
    }

    /// <summary>The layout thread has lines ready: one redraw, however many batches arrive before it runs.</summary>
    private void OnLinesReady()
    {
        if (Interlocked.Exchange(ref _redrawPosted, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _redrawPosted, 0);
            InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    private Wicked.Core.Settings.WickedSettings? _settings;
    private (bool InsertSpaces, int TabSize)? _indentGuess;
    private bool _indentGuessed;
    private (bool InsertSpaces, int TabSize)? _indentChosen;

    /// <summary>Indent Using Spaces / Tabs, Change Tab Display Size: this file's indentation, over the settings and the guess.</summary>
    public void SetIndentation(bool insertSpaces, int tabSize)
    {
        _indentChosen = (insertSpaces, Math.Clamp(tabSize, 1, 16));
        if (_settings is { } settings) ApplySettings(settings);
        InvalidateVisual();
    }

    /// <summary>How the file was indented, read where it was loaded (off this thread): used instead of reading it here.</summary>
    public void UseIndentationFromContent((bool InsertSpaces, int TabSize)? guess) => (_indentGuess, _indentGuessed) = (guess, true);

    /// <summary>Detect Indentation from Content: the file read again (on a worker) and what was picked by hand dropped.</summary>
    public async Task DetectIndentationAsync()
    {
        var text = Document.Text;
        var guess = await Task.Run(() => IndentationGuess.Guess(text));
        (_indentChosen, _indentGuess, _indentGuessed) = (null, guess, true);
        if (_settings is { } settings) ApplySettings(settings with { DetectIndentation = true });
        InvalidateVisual();
    }

    /// <summary>The settings that shape this editor: indentation and bracket closing over the language's rules, the palette surface.</summary>
    public void ApplySettings(Wicked.Core.Settings.WickedSettings settings)
    {
        // The user's settings, then the file's own indentation (editor.detectIndentation), then the project's .editorconfig
        // (it governs its files), then what was picked for this file in the status bar.
        _settings = settings;
        var options = (Language?.Options ?? EditOptions.Default) with
        {
            TabSize = Math.Clamp(settings.TabSize, 1, 16),
            InsertSpaces = settings.InsertSpaces,
            AutoClosePairs = settings.AutoClosingBrackets,
            AutoSurround = settings.AutoClosingBrackets,
        };
        if (settings.DetectIndentation)
        {
            if (!_indentGuessed) (_indentGuess, _indentGuessed) = (IndentationGuess.Guess(Document.Text), true);
            if (_indentGuess is { } guess) options = options with { InsertSpaces = guess.InsertSpaces, TabSize = guess.TabSize > 0 ? guess.TabSize : options.TabSize };
        }

        options = EditorConfig.Apply(options);
        if (_indentChosen is { } chosen) options = options with { InsertSpaces = chosen.InsertSpaces, TabSize = chosen.TabSize };
        _view.Options = options;
        _view.FollowPalette = settings.CodeColorTheme.Length > 0;
        _view.Theme = _services.EditorTheme;
        _solidCaret = settings.CursorBlinking == "solid";
        RestartBlink();
        _view.BracketColors = settings.BracketPairColorization;
        TabCompletion = settings.TabCompletion is "on" or "onlySnippets";
        _settingsWrap = WrapFrom(settings);
        _view.WordWrap = _wrapOverride ?? _settingsWrap;
        _view.ShowMinimap = settings.Minimap;
        _view.LineNumbers = settings.LineNumbers switch { "off" => LineNumbersMode.Off, "relative" => LineNumbersMode.Relative, _ => LineNumbersMode.On };
        _view.Rulers = settings.Rulers;
        _view.StickyScroll = settings.StickyScroll;
        _view.StickyMaxLines = settings.StickyScrollMaxLines;
        _view.ShowIndentGuides = settings.IndentGuides;
        _view.RenderWhitespace = Enum.TryParse<Wicked.Editor.Features.WhitespaceMode>(settings.RenderWhitespace, ignoreCase: true, out var mode) ? mode : Wicked.Editor.Features.WhitespaceMode.Selection;
        RequestFeatures();
        InvalidateVisual();
    }

    /// <summary>Scrolls <paramref name="offset"/> into sight without taking the keyboard (the find widget keeps it).</summary>
    public void Reveal(int offset)
    {
        _view.Reveal(offset);
        InvalidateVisual();
    }

    /// <summary>Brings the primary caret into sight and the keyboard to the editor (after go-to-line, a search hit).</summary>
    public void RevealCaret()
    {
        Focus();
        AfterCommand();
    }

    /// <summary>After a command: the caret back in sight and steady, the input method told, a redraw.</summary>
    private void AfterCommand(bool reveal = true)
    {
        if (reveal) _view.Reveal(Document.Primary.Active, Document.Primary.Upstream);
        RestartBlink();
        _ime.Changed();
        InvalidateVisual();
    }

    private bool _solidCaret;

    private void RestartBlink()
    {
        _view.CaretsVisible = true;
        _blink.Stop();
        if (_view.Focused && !_solidCaret) _blink.Start();
    }

    // ── Keys and text ────────────────────────────────────────────────────────────────────────────

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // An open suggestion list or hover takes its keys first (arrows, Enter, Tab, Escape).
        if (KeyPreview?.Invoke(e) == true || KeyPreviews.Any(p => p(e)))
        {
            e.Handled = true;
            return;
        }

        // A snippet being filled in takes Tab, Shift+Tab and Escape first; Tab may expand a typed prefix.
        if (e.Key == Key.Tab && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift
            && (SnippetStep(forward: e.KeyModifiers == KeyModifiers.None) || (e.KeyModifiers == KeyModifiers.None && TryTabCompletion())))
        {
            e.Handled = true;
            AfterCommand();
            return;
        }

        if (e.Key == Key.Escape && _snippet is { IsActive: true })
        {
            _snippet.Cancel();
            _snippet = null;
        }

        Func<string, string?>? context = null;
        foreach (var (gesture, command, when) in EditorKeymap.Effective)
        {
            if (!gesture.Matches(e)) continue;
            if (when is not null && !when.Applies(context ??= TopLevel.GetTopLevel(this) is IKeyContext window ? window.KeyContext : KeyContext)) continue;
            command.Run(this);
            e.Handled = true;
            AfterCommand();
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl)) return;
        _view.Preedit = null;
        if (TypePreview?.Invoke(e.Text) == true)
        {
            e.Handled = true;
            AfterCommand();
            return;
        }

        Edits.Type(Document, e.Text, Options);
        if (e.Text == ">" && Options.CloseTags != TagClosing.None) Edits.CloseTag(Document, Options.CloseTags);
        e.Handled = true;
        AfterCommand();
        Typed?.Invoke(e.Text);
    }

    internal void SetPreedit(string? text)
    {
        _view.Preedit = text;
        InvalidateVisual();
    }

    /// <summary>PageUp/PageDown: the carets and the view move together by a screen.</summary>
    public void Page(int direction, bool select)
    {
        var rows = Math.Max(1, (int)(_view.Height / _view.LineHeight) - 1);
        CaretRows(direction * rows, select);
        _view.ScrollBy(0, direction * rows * _view.LineHeight);
    }

    /// <summary>Up or down: by the rows on screen when lines wrap, by lines (stepping over folds) when they do not.</summary>
    internal void CaretRows(int rows, bool select)
    {
        if (_view.Wrapping) Edits.ByRows(Document, rows, select, _view.RowStep);
        else if (rows < 0) Edits.Up(Document, select, Options, -rows, StepLines);
        else Edits.Down(Document, select, Options, rows, StepLines);
    }

    /// <summary>Home: a wrapped row's start first, then the line's smart home.</summary>
    internal void LineHome(bool select)
    {
        if (_view.Wrapping) Edits.MoveCaretsOnRows(Document, select, s => (_view.RowHome(s.Active, s.Upstream) ?? Edits.SmartHome(Document.Text, s.Active), false));
        else Edits.Home(Document, select);
    }

    /// <summary>End: a wrapped row's end first, then the line's.</summary>
    internal void LineEnd(bool select)
    {
        if (_view.Wrapping) Edits.MoveCaretsOnRows(Document, select, s => _view.RowEnd(s.Active, s.Upstream));
        else Edits.End(Document, select);
    }

    private WordWrap _settingsWrap = WordWrap.Off;
    private WordWrap? _wrapOverride;

    /// <summary>How this editor wraps now (the settings', or Alt+Z's for this editor).</summary>
    public WordWrap WordWrap => _view.WordWrap;

    /// <summary>Alt+Z: wrap on or off for this editor, whatever the settings say (VS Code's View: Toggle Word Wrap).</summary>
    public void ToggleWordWrap()
    {
        var on = _view.WordWrap.Mode != WordWrapMode.Off;
        _wrapOverride = on ? WordWrap.Off : _settingsWrap.Mode != WordWrapMode.Off ? _settingsWrap : _settingsWrap with { Mode = WordWrapMode.On };
        _view.WordWrap = _wrapOverride;
        if (on) _view.ScrollTo(0, _view.ScrollY);
        RevealCaret();
    }

    /// <summary>VS Code's editor.wordWrap, editor.wordWrapColumn and editor.wrappingIndent.</summary>
    private static WordWrap WrapFrom(Wicked.Core.Settings.WickedSettings settings) => new(
        settings.WordWrap switch
        {
            "on" => WordWrapMode.On,
            "wordWrapColumn" => WordWrapMode.WordWrapColumn,
            "bounded" => WordWrapMode.Bounded,
            _ => WordWrapMode.Off,
        },
        Math.Clamp(settings.WordWrapColumn, 1, 10_000),
        settings.WrappingIndent switch
        {
            "none" => WrapIndent.None,
            "indent" => WrapIndent.Indent,
            "deepIndent" => WrapIndent.DeepIndent,
            _ => WrapIndent.Same,
        });

    public async Task CopyAsync()
    {
        _lastCopy = Edits.CopyText(Document);
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(_lastCopy.Text);
    }

    public async Task CutAsync()
    {
        _lastCopy = Edits.Cut(Document, Options);
        AfterCommand();
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(_lastCopy.Text);
    }

    public async Task PasteAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text)) return;
        // Whole lines copied here paste above the caret's line; the same text copied elsewhere pastes where the caret is.
        Edits.Paste(Document, text, _lastCopy.WholeLines && text == _lastCopy.Text);
        AfterCommand();
    }

    // ── Pointer ──────────────────────────────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed && GlyphMarginContext is { } context && _view.ShowGlyphMargin && point.Position.X < _view.BreakpointStrip)
        {
            context(_view.LineAt((float)point.Position.Y), point.Position);
            e.Handled = true;
            return;
        }

        if (point.Properties.IsRightButtonPressed && point.Position.X >= _view.GutterWidth)
        {
            // A right click outside the selection puts the caret there first, so the menu acts on what was clicked (VS Code).
            Focus();
            var (at, _) = _view.PositionAt((float)point.Position.X, (float)point.Position.Y);
            if (!Document.Selections.Any(s => !s.IsEmpty && s.Start <= at && at <= s.End)) Document.SetSelections([Selection.Caret(at)]);
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;
        Focus();
        var (x, y) = ((float)point.Position.X, (float)point.Position.Y);
        if (x >= _view.GutterWidth && ActionInlayAt(x, y) is { } action)
        {
            // A label that acts (a conflict's Accept): the click is its, not a caret move.
            InlayClicked?.Invoke(action.Line, action.Text);
            e.Handled = true;
            return;
        }

        var stickyRow = (int)(y / _view.LineHeight);
        if (stickyRow < _view.StickyLinesShown.Count && (!_view.ShowMinimap || x < _view.MinimapLeft) && !_view.VerticalThumb.Contains(x, y))
        {
            // A click on sticky scroll's band goes to that header, with it at the top of the view.
            var header = _view.StickyLinesShown[stickyRow];
            Document.SetSelections([Selection.Caret(Document.Text.LineStart(header))]);
            _view.ScrollTo(_view.ScrollX, _view.VisualOf(header) * _view.LineHeight);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_view.VerticalThumb.Contains(x, y))
        {
            _drag = Drag.VerticalThumb;
            _dragGrab = y - _view.VerticalThumb.Top;
        }
        else if (_view.HorizontalThumb.Contains(x, y))
        {
            _drag = Drag.HorizontalThumb;
            _dragGrab = x - _view.HorizontalThumb.Left;
        }
        else if (_view.ShowMinimap && x >= _view.MinimapLeft && x < _view.MinimapLeft + _view.MinimapWidth)
        {
            // On the slider: drag it; elsewhere: jump there, then drag.
            var slider = _view.MinimapSlider;
            if (!slider.Contains(x, y)) _view.MinimapClick(y);
            _drag = Drag.Minimap;
            _dragGrab = y - _view.MinimapSlider.Top;
        }
        else if (x >= Bounds.Width - 12)
        {
            // A click on the scrollbar's track jumps a page toward it.
            _view.ScrollBy(0, (y < _view.VerticalThumb.Top ? -1 : 1) * (float)Bounds.Height);
            InvalidateVisual();
            return;
        }
        else if (x < _view.GutterWidth && x >= _view.GutterWidth - 20 && FoldArrowAt(_view.LineAt(y)) is { } toggle)
        {
            toggle();
            e.Handled = true;
            return;
        }
        else if (x < _view.GutterWidth && _view.ShowGlyphMargin && x < _view.BreakpointStrip && GlyphMarginClicked is { } glyph)
        {
            glyph(_view.LineAt(y));
            e.Handled = true;
            return;
        }
        else if (x < _view.GutterWidth)
        {
            var line = _view.LineAt(y);
            _dragAnchor = line;
            _drag = Drag.Lines;
            SelectLines(line, line, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        }
        else
        {
            var (offset, upstream) = _view.PositionAt(x, y);
            var mods = e.KeyModifiers;
            if (ClickPreview?.Invoke(offset, mods) == true)
            {
                e.Handled = true;
                return;
            }

            if (mods.HasFlag(KeyModifiers.Alt) && mods.HasFlag(KeyModifiers.Shift))
            {
                _drag = Drag.Box;
                _boxAnchor = (_view.LineAt(y), _view.VisualColumnAt(x));
                BoxSelect(_boxAnchor.Line, _boxAnchor.Column);
            }
            else if (point.Properties.IsLeftButtonPressed && e.ClickCount == 2)
            {
                var (start, end) = TextNavigation.WordAt(Document.Text, offset);
                Document.SetSelections([new Selection(start, end)]);
                _drag = Drag.None;
            }
            else if (e.ClickCount >= 3)
            {
                var line = Document.Text.LineOf(offset);
                SelectLines(line, line, false);
                _dragAnchor = line;
                _drag = Drag.Lines;
            }
            else if (mods.HasFlag(KeyModifiers.Alt))
            {
                // Alt+click adds a caret, as in VS Code.
                Document.SetSelections([.. Document.Selections, Selection.Caret(offset)]);
                _drag = Drag.None;
            }
            else if (mods.HasFlag(KeyModifiers.Shift))
            {
                var primary = Document.Primary;
                Document.SetSelections([new Selection(primary.Anchor, offset)]);
                _dragAnchor = primary.Anchor;
                _drag = Drag.Text;
            }
            else
            {
                Document.BreakUndoGroup();
                Document.SetSelections([Selection.Caret(offset, upstream: upstream)]);
                _dragAnchor = offset;
                _drag = Drag.Text;
            }
        }

        e.Pointer.Capture(this);
        e.Handled = true;
        AfterCommand(reveal: false);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        var (x, y) = ((float)p.X, (float)p.Y);
        var overThumb = _view.VerticalThumb.Contains(x, y) || _view.HorizontalThumb.Contains(x, y);
        if (_drag == Drag.None)
        {
            Cursor = new Cursor(x < _view.GutterWidth || x >= (_view.ShowMinimap ? _view.MinimapLeft : Bounds.Width - 12) ? StandardCursorType.Arrow
                : ActionInlayAt(x, y) is not null ? StandardCursorType.Hand : StandardCursorType.Ibeam);
            var overGutter = x < _view.GutterWidth;
            if (overGutter != _view.GutterHover)
            {
                _view.GutterHover = overGutter;
                InvalidateVisual();
            }

            var overMinimap = _view.ShowMinimap && x >= _view.MinimapLeft && x < _view.MinimapLeft + _view.MinimapWidth;
            if (overMinimap != _view.MinimapHover)
            {
                _view.MinimapHover = overMinimap;
                InvalidateVisual();
            }

            if (overThumb != _view.ThumbActive)
            {
                _view.ThumbActive = overThumb;
                InvalidateVisual();
            }

            PointerOverText?.Invoke(overGutter || overThumb || x >= (_view.ShowMinimap ? _view.MinimapLeft : Bounds.Width - 12) ? -1 : _view.OffsetAt(x, y), new Point(x, y), e.KeyModifiers);
            return;
        }

        switch (_drag)
        {
            case Drag.VerticalThumb:
                _view.DragVerticalThumb(y - _dragGrab);
                break;
            case Drag.HorizontalThumb:
                _view.DragHorizontalThumb(x - _dragGrab);
                break;
            case Drag.Minimap:
                _view.MinimapDrag(y - _dragGrab);
                break;
            case Drag.Text:
                var (offset, upstream) = _view.PositionAt(x, y);
                Document.SetSelections([new Selection(_dragAnchor, offset, -1, upstream)]);
                _view.Reveal(offset, upstream);
                break;
            case Drag.Lines:
                SelectLines(_dragAnchor, _view.LineAt(y), false);
                break;
            case Drag.Box:
                BoxSelect(_view.LineAt(y), _view.VisualColumnAt(x));
                break;
        }

        AfterCommand(reveal: false);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        PointerOverText?.Invoke(-1, default, e.KeyModifiers);
        if (!_view.GutterHover && !_view.MinimapHover) return;
        _view.GutterHover = false;
        _view.MinimapHover = false;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _drag = Drag.None;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var step = _view.LineHeight * 3;
        var dx = (float)-e.Delta.X * step;
        var dy = (float)-e.Delta.Y * step;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) (dx, dy) = (dy, dx);
        _view.ScrollBy(dx, dy);
        Scrolled?.Invoke();
        e.Handled = true;
        InvalidateVisual();
    }

    private void SelectLines(int from, int to, bool extend)
    {
        var rope = Document.Text;
        var (first, last) = (Math.Min(from, to), Math.Max(from, to));
        var start = rope.LineStart(first);
        var end = last + 1 < rope.LineCount ? rope.LineStart(last + 1) : rope.Length;
        var selection = to >= from ? new Selection(start, end) : new Selection(end, start);
        if (extend) selection = new Selection(Document.Primary.Anchor, selection.Active);
        Document.SetSelections([selection]);
    }

    /// <summary>Alt+Shift+drag: one selection per line between the anchor and the pointer, at the same visual columns.</summary>
    private void BoxSelect(int line, int column)
    {
        var rope = Document.Text;
        var (fromLine, toLine) = (Math.Min(_boxAnchor.Line, line), Math.Max(_boxAnchor.Line, line));
        var list = new List<Selection>();
        for (var l = fromLine; l <= toLine; l++)
        {
            var text = rope.Line(l);
            var start = rope.LineStart(l);
            var anchor = start + TextNavigation.ColumnOfVisual(text, _boxAnchor.Column, Options.TabSize);
            var active = start + TextNavigation.ColumnOfVisual(text, column, Options.TabSize);
            list.Add(new Selection(anchor, active));
        }

        Document.SetSelections(list, line < _boxAnchor.Line ? 0 : list.Count - 1);
    }

    /// <summary>The input method's view of the editor: the caret's line, its selection, and where to put the candidate window.</summary>
    private sealed class EditorIme(CodeEditor editor) : TextInputMethodClient
    {
        public override Visual TextViewVisual => editor;

        public override bool SupportsPreedit => true;

        public override bool SupportsSurroundingText => true;

        public override string SurroundingText => editor.Document.Text.Line(editor.Document.Text.LineOf(editor.Document.Primary.Active));

        public override Rect CursorRectangle
        {
            get
            {
                var r = editor._view.PrimaryCaretRect;
                return new Rect(r.Left, r.Top, Math.Max(1, r.Width), r.Height);
            }
        }

        public override TextSelection Selection
        {
            get
            {
                var doc = editor.Document;
                var start = doc.Text.LineStart(doc.Text.LineOf(doc.Primary.Active));
                return new TextSelection(Math.Max(0, doc.Primary.Anchor - start), doc.Primary.Active - start);
            }

            set
            {
                var doc = editor.Document;
                var start = doc.Text.LineStart(doc.Text.LineOf(doc.Primary.Active));
                doc.SetSelections([new Wicked.Editor.Model.Selection(start + value.Start, start + value.End)]);
            }
        }

        public override void SetPreeditText(string? preeditText) => editor.SetPreedit(preeditText);

        public void Changed()
        {
            RaiseCursorRectangleChanged();
            RaiseSurroundingTextChanged();
            RaiseSelectionChanged();
        }
    }
}
