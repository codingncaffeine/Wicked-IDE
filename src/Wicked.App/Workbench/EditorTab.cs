using CommunityToolkit.Mvvm.ComponentModel;
using Wicked.App.Editor;
using Wicked.Core.Files;
using Wicked.Editor.Model;
using Wicked.Editor.Syntax;

namespace Wicked.App.Workbench;

/// <summary>
/// One open document in a group's tab strip. A preview tab (single-click in the explorer) is replaced by the next preview
/// until it is edited or double-clicked, as in VS Code. Its editor control is made on first show and kept while the tab lives.
/// </summary>
public sealed partial class EditorTab : ObservableObject
{
    private static int _untitled;

    public EditorTab(string? path, Document document, LanguageInfo? language, FileEncoding encoding, DateTime lastWriteUtc)
    {
        Path = path;
        Document = document;
        Language = language;
        Encoding = encoding;
        LastWriteUtc = lastWriteUtc;
        UntitledName = path is null ? $"Untitled-{Interlocked.Increment(ref _untitled)}" : null;
        document.DirtyChanged += () =>
        {
            OnPropertyChanged(nameof(IsDirty));
            if (document.IsDirty) IsPreview = false;
        };
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Tooltip))]
    private string? _path;

    [ObservableProperty]
    private bool _isPreview;

    /// <summary>Pinned (Ctrl+K Shift+Enter): kept at the front of the strip, not closed by Close Others or the keyboard.</summary>
    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private bool _isActive;

    /// <summary>What stands after the tab's name (Git's letter, a count of problems), as beside the file in the Explorer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge))]
    private string _badge = "";

    /// <summary>The tone the tab's name is drawn in; "" for a file nothing is said about.</summary>
    [ObservableProperty]
    private string _tone = "";

    public bool HasBadge => Badge.Length > 0;

    public Document Document { get; }

    public LanguageInfo? Language { get; private set; }

    public FileEncoding Encoding { get; set; }

    /// <summary>What the project's .editorconfig says for this file (resolved on a worker when it opened).</summary>
    public Wicked.Editor.Features.EditorConfigProperties EditorConfig { get; set; } = Wicked.Editor.Features.EditorConfigProperties.Empty;

    /// <summary>The file's time on disk when its text was last read or written here; a save that finds another time looks closer.</summary>
    public DateTime LastWriteUtc { get; set; }

    /// <summary>
    /// The text the file held at <see cref="LastWriteUtc"/>, or null when that is not known (a file that did not exist yet,
    /// unsaved text brought back over a file that has changed since). A file whose time changed but still holds this text
    /// was only touched.
    /// </summary>
    public Wicked.Editor.Text.Rope? SavedText { get; set; }

    /// <summary>Notes what the file holds on disk now (it was just read or written).</summary>
    public void OnDisk(DateTime lastWriteUtc, Wicked.Editor.Text.Rope text)
    {
        LastWriteUtc = lastWriteUtc;
        SavedText = text;
    }

    private string? UntitledName { get; }

    /// <summary>A name for a tab that shows generated text and has no file (a diff): shown in place of "Untitled-N".</summary>
    public string? Label { get; init; }

    public string Title => Path is null ? Label ?? UntitledName! : System.IO.Path.GetFileName(Path);

    public string Tooltip => Path ?? ViewPath ?? Label ?? UntitledName!;

    /// <summary>The file a view tab shows (an image, a Markdown preview), for its tooltip and so it is not opened twice.</summary>
    public string? ViewPath { get; init; }

    public bool IsDirty => Document.IsDirty;

    /// <summary>The editor control, made by the group view the first time the tab is shown.</summary>
    public CodeEditor? Editor { get; private set; }

    /// <summary>A tab that shows a view of its own instead of an editor (a diff); made the first time it is shown.</summary>
    public Func<Avalonia.Controls.Control>? ViewFactory { get; init; }

    /// <summary>
    /// For a tab with a view of its own: what brings it back after a restart (a <see cref="Wicked.Core.Settings.SessionTab"/>
    /// kind, with <see cref="ViewPath"/> as its file), or null for a view that belongs to its moment (a comparison, a review).
    /// </summary>
    public string? ComesBackAs { get; init; }

    private Avalonia.Controls.Control? _view;

    public Avalonia.Controls.Control? CustomView => ViewFactory is null ? null : _view ??= ViewFactory();

    /// <summary>The tab's own view when it has been made (the tab was shown at least once); asking does not make it.</summary>
    public Avalonia.Controls.Control? ViewIfMade => _view;

    /// <summary>The tab's editor was made (the first time the tab was shown).</summary>
    public event Action<CodeEditor>? EditorCreated;

    /// <summary>How the file was indented when it was read (on the worker that read it), for editor.detectIndentation.</summary>
    internal (bool InsertSpaces, int TabSize)? Indentation { get; init; }

    internal bool IndentationRead { get; init; }

    /// <summary>Whether showing this tab gives its editor the keyboard: an Explorer click previews and leaves it in the tree.</summary>
    public bool FocusOnShow { get; set; } = true;

    public CodeEditor EditorFor(EditorServices services, Wicked.Core.Settings.WickedSettings settings, SnippetLibrary? snippets = null)
    {
        if (Editor is not null) return Editor;
        Editor = new CodeEditor(services, Document, Language) { EditorConfig = EditorConfig, Snippets = snippets, FilePath = Path };
        if (IndentationRead) Editor.UseIndentationFromContent(Indentation);
        Editor.ApplySettings(settings);
        EditorCreated?.Invoke(Editor);
        return Editor;
    }

    /// <summary>
    /// Change Language Mode: the tab's editor is let go and the next show makes one for the new language (highlighting,
    /// comments, brackets, folding and snippets all follow the language from its start).
    /// </summary>
    public void ChangeLanguage(LanguageInfo? language)
    {
        Language = language;
        var old = Editor;
        Editor = null;
        old?.Close();
    }

    /// <summary>After Save As: a new name may mean a new language.</summary>
    public void Renamed(string path)
    {
        Path = path;
        Language = Languages.ForFile(path);
        if (Editor is not null) Editor.FilePath = path;
    }

    public void Close() => Editor?.Close();
}
