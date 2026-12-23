# Key bindings

Wicked reads `keybindings.json` from its config folder, in VS Code's format, so a file from VS Code mostly works as it
is. The Keyboard Shortcuts editor (Ctrl+K Ctrl+S) writes the same file, and it leaves your comments and your layout
alone when it does.

```jsonc
[
  // Delete the line, but only in Markdown files.
  { "key": "ctrl+e", "command": "editor.action.deleteLines", "when": "editorTextFocus && editorLangId == markdown" },
  // Take a default away.
  { "key": "ctrl+w", "command": "-workbench.action.closeActiveEditor" }
]
```

## When a binding applies

A binding with a `when` clause applies only while the clause is true. When it is false, the key goes to the next
binding that has it, and finally to the default. A clause that can't be read never applies, and Wicked tells you which
one it is.

A clause is made of context keys joined with these operators:

| Operator | Meaning | Example |
| --- | --- | --- |
| `!` | not | `!terminalFocus` |
| `&&` | and | `editorTextFocus && !editorReadonly` |
| `\|\|` | or | `terminalFocus \|\| filesExplorerFocus` |
| `==`, `!=` | equals, does not equal | `editorLangId == python` |
| `=~` | matches a regular expression | `resourceFilename =~ /\.test\.ts$/` |
| `<`, `<=`, `>`, `>=` | compares numbers | |
| `( )` | groups | `inDebugMode && (editorTextFocus \|\| panelVisible)` |

`&&` binds more tightly than `||`. A value with a space in it goes in single quotes: `resourceFilename == 'My Notes.md'`.
A key that Wicked doesn't have counts as false, the same as in VS Code.

## Context keys

| Key | True when |
| --- | --- |
| `editorTextFocus` | the keyboard is in a code editor's text |
| `editorFocus` | the keyboard is in a code editor or one of its boxes, such as Find |
| `textInputFocus`, `inputFocus` | the keyboard is in an editor or a text box |
| `terminalFocus` | the keyboard is in a terminal |
| `filesExplorerFocus` | the keyboard is in the Explorer |
| `listFocus` | the keyboard is in a list or a tree |
| `editorHasSelection` | the active editor has text selected |
| `editorHasMultipleSelections` | the active editor has more than one caret |
| `editorReadonly` | the active editor can't be edited |
| `findWidgetVisible` | the active editor's Find box is open |
| `editorIsOpen` | an editor is open |
| `inDebugMode` | a debug session is running |
| `sideBarVisible`, `panelVisible`, `auxiliaryBarVisible` | the side bar, the bottom panel or the assistant is showing |
| `explorerViewletVisible`, `searchViewletVisible` | the Explorer or Search is showing in the side bar |
| `inQuickOpen` | the command palette or another quick list is open |
| `inZenMode`, `isFullscreen` | Zen Mode or full screen is on |
| `isLinux`, `isWindows`, `isMac` | Wicked is running on that system |

These keys have a value to compare with:

| Key | Value |
| --- | --- |
| `editorLangId`, `resourceLangId` | the active editor's language, by VS Code's id (`csharp`, `python`, `markdown`, `plaintext`) |
| `resourceExtname` | the file's extension, with its dot (`.cs`) |
| `resourceFilename` | the file's name (`Program.cs`) |
