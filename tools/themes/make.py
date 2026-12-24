#!/usr/bin/env python3
"""Writes the built-in themes that are made from well-known palettes into src/Wicked.App/Themes/Builtin.

    python3 -I tools/themes/make.py            writes every theme and says what it had to adjust
    python3 -I tools/themes/make.py --check    writes nothing; fails when a file on disk differs from what would be written

Each theme below names its palette's own colors for the parts of the window, the terminal and the code. Two things are
worked out here and not written by hand: the faint tints (the accent behind a selection, the match and the added line),
and the nudges that keep the window readable. A palette's own gray for "muted" text or its accent on a light ground is
often below what WCAG asks for, so such a color is moved toward the text color (or darkened, or lightened) in small
steps until it passes, and the run says which ones moved. Syntax colors are never changed.

The palettes are their authors' (see THIRD-PARTY-NOTICES.md); the files this writes are Wicked's own.
"""
import json
import os
import sys

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "src", "Wicked.App", "Themes", "Builtin")


def rgb(color):
    color = color.lstrip("#")
    return tuple(int(color[i:i + 2], 16) for i in (0, 2, 4))


def hexa(triple):
    return "#" + "".join(f"{max(0, min(255, round(v))):02X}" for v in triple)


def mix(a, b, share):
    """a moved toward b by share (0 = a, 1 = b)."""
    return hexa(tuple(x + (y - x) * share for x, y in zip(rgb(a), rgb(b))))


def over(color, ground):
    """A color written with an alpha (#RRGGBBAA), as it looks on a ground."""
    color = color.lstrip("#")
    if len(color) != 8:
        return "#" + color.upper()
    return mix(ground, "#" + color[:6], int(color[6:], 16) / 255)


def luminance(color):
    def channel(v):
        v /= 255
        return v / 12.92 if v <= 0.03928 else ((v + 0.055) / 1.055) ** 2.4
    r, g, b = (channel(v) for v in rgb(color))
    return 0.2126 * r + 0.7152 * g + 0.0722 * b


def contrast(a, b):
    la, lb = luminance(a), luminance(b)
    return (max(la, lb) + 0.05) / (min(la, lb) + 0.05)


def readable(color, grounds, least, toward, note, moved):
    """color, moved toward another color until it stands out from every ground by at least `least`."""
    start = color
    # Each step is a share of the whole way, counted from the start: a step taken from the last one can round to nothing.
    for step in range(1, 51):
        if all(contrast(color, g) >= least for g in grounds):
            break
        color = mix(start, toward, step / 50)
    if color.upper() != start.upper():
        moved.append(f"{note}: {start} -> {color}")
    return color


def theme(name, file, kind, credit, *, ground, tabs, sidebar, surface, editor, raised, hover, pressed, border_subtle, border, text, text2, muted,
          accent, accent_hover, success, warning, danger, editor_fg, line, cursor, line_no, line_no_active, ansi, code, brackets, italic_comments=True,
          selection_alpha="40", marks=None):
    return dict(locals())


# The colors of a file's state on its name where a palette has none of its own: the ones Visual Studio Code gives every
# theme of that kind, which is how the palette looks to the people who use it there.
PLAIN_MARKS = {
    "dark": dict(added="#81b88b", untracked="#73c991", modified="#e2c08d", deleted="#c74e39", renamed="#73c991", conflict="#e4676b"),
    "light": dict(added="#587c0c", untracked="#007100", modified="#895503", deleted="#ad0707", renamed="#007100", conflict="#ad0707"),
}
MARK_KEYS = dict(added="gitDecoration.addedResourceForeground", untracked="gitDecoration.untrackedResourceForeground", modified="gitDecoration.modifiedResourceForeground",
                 deleted="gitDecoration.deletedResourceForeground", renamed="gitDecoration.renamedResourceForeground", conflict="gitDecoration.conflictingResourceForeground")


def build(t, moved):
    dark = t["kind"] == "dark"
    far = "#FFFFFF" if dark else "#000000"
    grounds = [t["surface"], t["editor"], t["raised"], t["ground"]]
    note = t["name"]
    text = readable(t["text"], grounds, 4.6, far, f"{note} text", moved)
    text2 = readable(t["text2"], grounds, 4.6, text, f"{note} secondary text", moved)
    muted = readable(t["muted"], grounds, 3.1, text, f"{note} muted text", moved)
    accent = readable(t["accent"], [t["surface"]], 3.1, far, f"{note} accent", moved)
    # What is written on the accent (a button's label): the ground or white, whichever reads; an accent neither reads on moves on.
    on_accent = None
    first = accent
    for step in range(0, 51):
        accent = mix(first, far, step / 50) if step else first
        candidates = sorted(["#FFFFFF", t["editor"], "#1A1A1A"], key=lambda c: -contrast(c, accent))
        if contrast(candidates[0], accent) >= 4.6:
            on_accent = candidates[0]
            break
    if on_accent is None:
        raise SystemExit(f"{note}: nothing reads on the accent {accent}")
    if accent.upper() != first.upper():
        moved.append(f"{note} accent, for the text on it: {first} -> {accent}")
    accent_hover = t["accent_hover"] if accent.upper() == t["accent"].upper() else mix(accent, far, 0.12)
    success = readable(t["success"], [t["surface"]], 3.1, far, f"{note} success", moved)
    warning = readable(t["warning"], [t["surface"]], 3.1, far, f"{note} warning", moved)
    danger = readable(t["danger"], [t["surface"]], 3.1, far, f"{note} danger", moved)
    editor_fg = readable(t["editor_fg"], [t["editor"]], 4.6, far, f"{note} editor text", moved)

    def up(color):
        return color.upper()

    colors = {
        "wicked.Brush.Ground": up(t["ground"]), "wicked.Brush.Tabs": up(t["tabs"]), "wicked.Brush.SideBar": up(t["sidebar"]),
        "wicked.Brush.Assistant": up(t["sidebar"]), "wicked.Brush.Surface": up(t["surface"]), "wicked.Brush.Editor": up(t["editor"]),
        "wicked.Brush.Raised": up(t["raised"]), "wicked.Brush.Hover": up(t["hover"]), "wicked.Brush.Pressed": up(t["pressed"]),
        "wicked.Brush.Border.Subtle": up(t["border_subtle"]), "wicked.Brush.Border": up(t["border"]), "wicked.Brush.Border.Focus": up(accent),
        "wicked.Brush.Text": up(text), "wicked.Brush.Text.Secondary": up(text2), "wicked.Brush.Text.Muted": up(muted),
        "wicked.Brush.Text.OnAccent": up(on_accent), "wicked.Brush.Accent": up(accent), "wicked.Brush.Accent.Hover": up(accent_hover),
        "wicked.Brush.Accent.Subtle": up(accent) + "2E", "wicked.Brush.Success": up(success), "wicked.Brush.Warning": up(warning),
        "wicked.Brush.Danger": up(danger), "wicked.Brush.Match": up(warning) + "45", "wicked.Brush.Inserted": up(success) + "40",
        "wicked.Brush.Caption.Close": up(danger),
        "editor.background": up(t["editor"]), "editor.foreground": up(editor_fg), "editor.lineHighlightBackground": up(t["line"]),
        "editor.selectionBackground": up(accent) + t["selection_alpha"], "editorCursor.foreground": up(t["cursor"]),
        "editorLineNumber.foreground": up(t["line_no"]), "editorLineNumber.activeForeground": up(t["line_no_active"]),
        "editorBracketHighlight.foreground1": up(t["brackets"][0]), "editorBracketHighlight.foreground2": up(t["brackets"][1]),
        "editorBracketHighlight.foreground3": up(t["brackets"][2]), "editorBracketHighlight.unexpectedBracket.foreground": up(danger),
        "editorBracketMatch.border": up(accent) + "99",
        "terminal.background": up(t["editor"]), "terminal.foreground": up(editor_fg),
    }
    # A file's state on its name, read on the side bar, the tab strip and the open tab.
    marks = dict(PLAIN_MARKS[t["kind"]])
    marks.update(t["marks"] or {})
    for state, key in MARK_KEYS.items():
        colors[key] = up(readable(over(marks[state], t["sidebar"]), [t["sidebar"], t["tabs"], t["editor"]], 3.1, text, f"{note} {state} file", moved))
    names = ["Black", "Red", "Green", "Yellow", "Blue", "Magenta", "Cyan", "White"]
    for i, n in enumerate(names):
        colors["terminal.ansi" + n] = up(t["ansi"][i])
    for i, n in enumerate(names):
        colors["terminal.ansiBright" + n] = up(t["ansi"][8 + i])

    c = t["code"]

    def rule(scopes, key, style=None):
        value = c[key]
        if isinstance(value, tuple):
            value, style = value
        settings = {"foreground": up(value)}
        if style:
            settings["fontStyle"] = style
        return {"scope": scopes, "settings": settings}

    tokens = [
        rule(["comment", "punctuation.definition.comment"], "comment", "italic" if t["italic_comments"] else None),
        rule(["string", "string.quoted", "markup.inline.raw"], "string"),
        rule(["constant.numeric", "constant.other.color"], "number"),
        rule(["constant.language", "variable.language", "support.constant"], "constant"),
        rule(["keyword", "keyword.control", "storage", "storage.modifier"], "keyword"),
        rule(["storage.type"], "storage" if "storage" in c else "keyword"),
        rule(["keyword.operator"], "operator"),
        rule(["constant.character.escape", "string.regexp", "constant.other.placeholder"], "escape"),
        rule(["entity.name.function", "support.function", "meta.function-call.generic", "variable.function"], "function"),
        rule(["entity.name.type", "entity.name.class", "entity.name.namespace", "support.type", "support.class", "entity.other.inherited-class"], "type"),
        rule(["variable", "variable.other", "support.variable", "meta.definition.variable"], "variable"),
        rule(["variable.parameter"], "parameter" if "parameter" in c else "variable"),
        rule(["punctuation", "meta.brace", "punctuation.separator", "punctuation.terminator"], "punctuation"),
        rule(["meta.decorator", "entity.name.function.decorator", "punctuation.decorator", "meta.attribute", "keyword.other.important"], "decorator"),
        rule(["entity.name.tag", "punctuation.definition.tag"], "tag"),
        rule(["entity.other.attribute-name"], "attribute"),
        rule(["support.type.property-name", "meta.object-literal.key", "entity.name.tag.yaml"], "property"),
        rule(["markup.heading", "entity.name.section"], "heading", "bold"),
        {"scope": ["markup.bold"], "settings": {"fontStyle": "bold"}},
        {"scope": ["markup.italic", "markup.quote"], "settings": {"fontStyle": "italic"}},
        rule(["markup.underline.link", "string.other.link"], "link", "underline"),
        rule(["markup.inserted"], "inserted"),
        rule(["markup.deleted", "invalid", "invalid.illegal"], "deleted"),
        rule(["markup.changed"], "changed"),
    ]
    return {"name": t["name"], "type": t["kind"], "colors": colors, "tokenColors": tokens}


def write(t, built):
    lines = ["{", f'  "name": {json.dumps(built["name"], ensure_ascii=False)},', f'  "type": "{built["type"]}",', '  "colors": {']
    items = list(built["colors"].items())
    for i in range(0, len(items), 3):
        row = ", ".join(f'"{k}": "{v}"' for k, v in items[i:i + 3])
        lines.append("    " + row + ("," if i + 3 < len(items) else ""))
    lines += ["  },", '  "tokenColors": [']
    for i, token in enumerate(built["tokenColors"]):
        lines.append("    " + json.dumps(token, ensure_ascii=False) + ("," if i + 1 < len(built["tokenColors"]) else ""))
    lines += ["  ]", "}", ""]
    return "\n".join(lines)


THEMES = [
    theme("GitHub Dark", "github-dark", "dark", "GitHub's Primer colors",
          ground="#010409", tabs="#010409", sidebar="#010409", surface="#0d1117", editor="#0d1117", raised="#161b22", hover="#21262d", pressed="#30363d",
          border_subtle="#21262d", border="#30363d", text="#e6edf3", text2="#b1bac4", muted="#7d8590", accent="#2f81f7", accent_hover="#58a6ff",
          success="#3fb950", warning="#d29922", danger="#f85149", editor_fg="#e6edf3", line="#161b22", cursor="#2f81f7", line_no="#6e7681", line_no_active="#e6edf3",
          ansi=["#484f58", "#ff7b72", "#3fb950", "#d29922", "#58a6ff", "#bc8cff", "#39c5cf", "#b1bac4", "#6e7681", "#ffa198", "#56d364", "#e3b341", "#79c0ff", "#d2a8ff", "#56d4dd", "#ffffff"],
          code=dict(comment="#8b949e", string="#a5d6ff", number="#79c0ff", constant="#79c0ff", keyword="#ff7b72", operator="#ff7b72", escape="#7ee787", function="#d2a8ff",
                    type="#ffa657", variable="#e6edf3", punctuation="#e6edf3", decorator="#d2a8ff", tag="#7ee787", attribute="#79c0ff", property="#79c0ff", heading="#79c0ff",
                    link="#a5d6ff", inserted="#7ee787", deleted="#ffa198", changed="#ffa657"),
          brackets=["#79c0ff", "#56d364", "#e3b341"], italic_comments=False,
          marks=dict(added="#3fb950", untracked="#3fb950", modified="#d29922", deleted="#f85149", renamed="#3fb950", conflict="#db6d28")),
    theme("GitHub Light", "github-light", "light", "GitHub's Primer colors",
          ground="#f6f8fa", tabs="#f6f8fa", sidebar="#f6f8fa", surface="#ffffff", editor="#ffffff", raised="#f6f8fa", hover="#eaeef2", pressed="#d0d7de",
          border_subtle="#d8dee4", border="#d0d7de", text="#1f2328", text2="#424a53", muted="#656d76", accent="#0969da", accent_hover="#0550ae",
          success="#1a7f37", warning="#9a6700", danger="#d1242f", editor_fg="#1f2328", line="#f6f8fa", cursor="#0969da", line_no="#8c959f", line_no_active="#1f2328",
          ansi=["#24292f", "#cf222e", "#116329", "#4d2d00", "#0969da", "#8250df", "#1b7c83", "#6e7781", "#57606a", "#a40e26", "#1a7f37", "#633c01", "#218bff", "#a475f9", "#3192aa", "#8c959f"],
          code=dict(comment="#6e7781", string="#0a3069", number="#0550ae", constant="#0550ae", keyword="#cf222e", operator="#cf222e", escape="#116329", function="#8250df",
                    type="#953800", variable="#1f2328", punctuation="#1f2328", decorator="#8250df", tag="#116329", attribute="#0550ae", property="#0550ae", heading="#0550ae",
                    link="#0a3069", inserted="#116329", deleted="#82071e", changed="#953800"),
          brackets=["#0969da", "#1a7f37", "#9a6700"], italic_comments=False, selection_alpha="33",
          marks=dict(added="#1a7f37", untracked="#1a7f37", modified="#9a6700", deleted="#d1242f", renamed="#1a7f37", conflict="#bc4c00")),
    theme("One Dark", "one-dark", "dark", "Atom's One Dark",
          ground="#21252b", tabs="#21252b", sidebar="#21252b", surface="#282c34", editor="#282c34", raised="#2c313a", hover="#323842", pressed="#3e4451",
          border_subtle="#2f343d", border="#3e4451", text="#d7dae0", text2="#abb2bf", muted="#7f848e", accent="#61afef", accent_hover="#7ebdf2",
          success="#98c379", warning="#e5c07b", danger="#e06c75", editor_fg="#abb2bf", line="#2c313c", cursor="#528bff", line_no="#495162", line_no_active="#abb2bf",
          ansi=["#3f4451", "#e06c75", "#98c379", "#e5c07b", "#61afef", "#c678dd", "#56b6c2", "#d7dae0", "#4f5666", "#ff616e", "#a5e075", "#f0a45d", "#4dc4ff", "#de73ff", "#4cd1e0", "#e6e6e6"],
          code=dict(comment="#7f848e", string="#98c379", number="#d19a66", constant="#d19a66", keyword="#c678dd", operator="#56b6c2", escape="#56b6c2", function="#61afef",
                    type="#e5c07b", variable="#e06c75", parameter="#abb2bf", punctuation="#abb2bf", decorator="#61afef", tag="#e06c75", attribute="#d19a66", property="#e06c75",
                    heading="#e06c75", link="#61afef", inserted="#98c379", deleted="#e06c75", changed="#e5c07b"),
          brackets=["#d19a66", "#c678dd", "#56b6c2"]),
    theme("Dracula", "dracula", "dark", "Dracula",
          ground="#21222c", tabs="#191a21", sidebar="#21222c", surface="#282a36", editor="#282a36", raised="#343746", hover="#3c3f51", pressed="#44475a",
          border_subtle="#343746", border="#44475a", text="#f8f8f2", text2="#d5d6dc", muted="#6272a4", accent="#bd93f9", accent_hover="#caa9fa",
          success="#50fa7b", warning="#f1fa8c", danger="#ff5555", editor_fg="#f8f8f2", line="#343746", cursor="#f8f8f2", line_no="#6272a4", line_no_active="#f8f8f2",
          ansi=["#21222c", "#ff5555", "#50fa7b", "#f1fa8c", "#bd93f9", "#ff79c6", "#8be9fd", "#f8f8f2", "#6272a4", "#ff6e6e", "#69ff94", "#ffffa5", "#d6acff", "#ff92df", "#a4ffff", "#ffffff"],
          code=dict(comment="#6272a4", string="#f1fa8c", number="#bd93f9", constant="#bd93f9", keyword="#ff79c6", operator="#ff79c6", escape="#ff79c6", function="#50fa7b",
                    type=("#8be9fd", "italic"), variable="#f8f8f2", parameter=("#ffb86c", "italic"), punctuation="#f8f8f2", decorator="#50fa7b", tag="#ff79c6",
                    attribute=("#50fa7b", "italic"), property="#8be9fd", heading="#bd93f9", link="#8be9fd", inserted="#50fa7b", deleted="#ff5555", changed="#ffb86c"),
          brackets=["#ff79c6", "#8be9fd", "#50fa7b"], italic_comments=False,
          marks=dict(added="#50fa7b", untracked="#50fa7b", modified="#8be9fd", deleted="#ff5555", renamed="#50fa7b", conflict="#ffb86c")),
    theme("Monokai", "monokai", "dark", "Monokai",
          ground="#1e1f1c", tabs="#1e1f1c", sidebar="#1e1f1c", surface="#272822", editor="#272822", raised="#34352f", hover="#3e3d32", pressed="#49483e",
          border_subtle="#34352f", border="#49483e", text="#f8f8f2", text2="#cfcfc2", muted="#90908a", accent="#66d9ef", accent_hover="#8be5f5",
          success="#a6e22e", warning="#e6db74", danger="#f92672", editor_fg="#f8f8f2", line="#3e3d32", cursor="#f8f8f0", line_no="#90908a", line_no_active="#c2c2bf",
          ansi=["#333333", "#c4265e", "#86b42b", "#b3b42b", "#6a7ec8", "#8c6bc8", "#56adbc", "#e3e3dd", "#666666", "#f92672", "#a6e22e", "#e2e22e", "#819aff", "#ae81ff", "#66d9ef", "#f8f8f2"],
          code=dict(comment="#88846f", string="#e6db74", number="#ae81ff", constant="#ae81ff", keyword="#f92672", storage=("#66d9ef", "italic"), operator="#f92672", escape="#ae81ff",
                    function="#a6e22e", type="#a6e22e", variable="#f8f8f2", parameter=("#fd971f", "italic"), punctuation="#f8f8f2", decorator="#a6e22e", tag="#f92672",
                    attribute="#a6e22e", property="#66d9ef", heading="#a6e22e", link="#66d9ef", inserted="#a6e22e", deleted="#f92672", changed="#e6db74"),
          brackets=["#66d9ef", "#a6e22e", "#fd971f"], italic_comments=False),
    theme("Ayu Dark", "ayu-dark", "dark", "Ayu",
          ground="#0d1017", tabs="#0d1017", sidebar="#0d1017", surface="#0d1017", editor="#10141c", raised="#141821", hover="#1b1f29", pressed="#232834",
          border_subtle="#1b1f29", border="#262b36", text="#bfbdb6", text2="#a6a49e", muted=over("#c4d6fe6b", "#10141c"), accent="#e6b450", accent_hover="#f0c56a",
          success="#aad94c", warning="#ffb454", danger="#d95757", editor_fg=over("#fcf8ecbd", "#10141c"), line="#161a24", cursor="#e6b450",
          line_no=over("#c4d6fe46", "#10141c"), line_no_active=over("#c4d6fe6b", "#10141c"),
          ansi=["#1b1f29", "#f06b73", "#70bf56", "#fdb04c", "#4fbfff", "#d0a1ff", "#93e2c8", "#c7c7c7", "#686868", "#f07178", "#aad94c", "#ffb454", "#59c2ff", "#d2a6ff", "#95e6cb", "#ffffff"],
          code=dict(comment="#5a6673", string="#aad94c", number="#d2a6ff", constant="#d2a6ff", keyword="#ff8f40", operator="#f29668", escape="#95e6cb", function="#ffb454",
                    type="#59c2ff", variable=over("#fcf8ecbd", "#10141c"), parameter="#d2a6ff", punctuation=over("#fcf8ecbd", "#10141c"), decorator="#e6c08a", tag="#39bae6",
                    attribute="#ffb454", property="#39bae6", heading="#aad94c", link="#39bae6", inserted="#70bf56", deleted="#f26d78", changed="#73b8ff"),
          brackets=["#ffb454", "#d2a6ff", "#39bae6"],
          marks=dict(added="#70bf56", untracked="#70bf56", modified="#73b8ff", deleted="#f26d78", renamed="#73b8ff", conflict="#d95757")),
    theme("Ayu Mirage", "ayu-mirage", "dark", "Ayu",
          ground="#1f2430", tabs="#1f2430", sidebar="#1f2430", surface="#1f2430", editor="#242936", raised="#282e3b", hover="#2f3645", pressed="#3a4254",
          border_subtle="#2b3140", border="#3a4254", text="#cccac2", text2="#b3b1ad", muted=over("#d3e3fc73", "#242936"), accent="#ffcc66", accent_hover="#ffd98c",
          success="#87d96c", warning="#ffad66", danger="#ff6666", editor_fg=over("#fefaecc4", "#242936"), line="#1a1f29", cursor="#ffcc66",
          line_no=over("#d3e3fc39", "#242936"), line_no_active=over("#d3e3fc73", "#242936"),
          ansi=["#171b24", "#f28273", "#87d96c", "#fcca60", "#6acdff", "#ddbbff", "#93e2c8", "#c7c7c7", "#686868", "#f28779", "#d5ff80", "#ffcd66", "#73d0ff", "#dfbfff", "#95e6cb", "#ffffff"],
          code=dict(comment="#6e7c8f", string="#d5ff80", number="#dfbfff", constant="#dfbfff", keyword="#ffa659", operator="#f29e74", escape="#95e6cb", function="#ffcd66",
                    type="#73d0ff", variable=over("#fefaecc4", "#242936"), parameter="#dfbfff", punctuation=over("#fefaecc4", "#242936"), decorator="#ffdfb3", tag="#5ccfe6",
                    attribute="#ffcd66", property="#5ccfe6", heading="#d5ff80", link="#5ccfe6", inserted="#87d96c", deleted="#f27983", changed="#80bfff"),
          brackets=["#ffcd66", "#dfbfff", "#5ccfe6"],
          marks=dict(added="#87d96c", untracked="#87d96c", modified="#80bfff", deleted="#f27983", renamed="#80bfff", conflict="#ff6666")),
    theme("Ayu Light", "ayu-light", "light", "Ayu",
          ground="#f8f9fa", tabs="#f8f9fa", sidebar="#f8f9fa", surface="#f8f9fa", editor="#fcfcfc", raised="#ffffff", hover="#eceef0", pressed="#dfe2e6",
          border_subtle="#e7eaed", border="#d8dce0", text=over("#020a12a3", "#fcfcfc"), text2="#6b7075", muted=over("#021a3c7a", "#fcfcfc"), accent="#f29718", accent_hover="#d98200",
          success="#6cbf43", warning="#e7a100", danger="#e65050", editor_fg=over("#020a12a3", "#fcfcfc"), line=over("#021a3c0c", "#fcfcfc"), cursor="#f29718",
          line_no=over("#021a3c31", "#fcfcfc"), line_no_active=over("#021a3c62", "#fcfcfc"),
          ansi=["#000000", "#f06b6c", "#6cbf43", "#e7a100", "#21a1e2", "#a176cb", "#4abc96", "#c7c7c7", "#686868", "#f07171", "#86b300", "#eba400", "#22a4e6", "#a37acc", "#4cbf99", "#d1d1d1"],
          code=dict(comment="#adaeb1", string="#86b300", number="#a37acc", constant="#a37acc", keyword="#fa8532", operator="#ed9366", escape="#4cbf99", function="#eba400",
                    type="#22a4e6", variable=over("#020a12a3", "#fcfcfc"), parameter="#a37acc", punctuation=over("#020a12a3", "#fcfcfc"), decorator="#e59645", tag="#55b4d4",
                    attribute="#eba400", property="#55b4d4", heading="#86b300", link="#55b4d4", inserted="#6cbf43", deleted="#ff7383", changed="#478acc"),
          brackets=["#eba400", "#a37acc", "#55b4d4"], selection_alpha="33",
          marks=dict(added="#6cbf43", untracked="#6cbf43", modified="#478acc", deleted="#ff7383", renamed="#478acc", conflict="#e65050")),
    theme("Tokyo Night", "tokyo-night", "dark", "Tokyo Night",
          ground="#16161e", tabs="#16161e", sidebar="#16161e", surface="#16161e", editor="#1a1b26", raised="#202330", hover="#262a3d", pressed="#2c324a",
          border_subtle="#232538", border="#363b54", text="#c0caf5", text2="#a9b1d6", muted="#787c99", accent="#7aa2f7", accent_hover="#92b3f9",
          success="#9ece6a", warning="#e0af68", danger="#f7768e", editor_fg="#a9b1d6", line="#1e202e", cursor="#c0caf5", line_no="#363b54", line_no_active="#787c99",
          ansi=["#363b54", "#f7768e", "#73daca", "#e0af68", "#7aa2f7", "#bb9af7", "#7dcfff", "#787c99", "#363b54", "#f7768e", "#73daca", "#e0af68", "#7aa2f7", "#bb9af7", "#7dcfff", "#acb0d0"],
          code=dict(comment="#51597d", string="#9ece6a", number="#ff9e64", constant="#ff9e64", keyword="#bb9af7", operator="#89ddff", escape="#89ddff", function="#7aa2f7",
                    type="#0db9d7", variable="#c0caf5", parameter="#e0af68", punctuation="#9abdf5", decorator="#bb9af7", tag="#f7768e", attribute="#bb9af7", property="#73daca",
                    heading="#89ddff", link="#73daca", inserted="#449dab", deleted="#f7768e", changed="#6183bb"),
          brackets=["#698cd6", "#68b3de", "#9a7ecc"],
          marks=dict(added="#449dab", untracked="#449dab", modified="#6183bb", deleted="#914c54", renamed="#449dab", conflict="#e0af68cc")),
    theme("Tokyo Night Storm", "tokyo-night-storm", "dark", "Tokyo Night",
          ground="#1f2335", tabs="#1f2335", sidebar="#1f2335", surface="#1f2335", editor="#24283b", raised="#2c324a", hover="#333a55", pressed="#3b4261",
          border_subtle="#2a2f45", border="#3b4261", text="#c0caf5", text2="#a9b1d6", muted="#8089b3", accent="#7aa2f7", accent_hover="#92b3f9",
          success="#9ece6a", warning="#e0af68", danger="#f7768e", editor_fg="#a9b1d6", line="#292e42", cursor="#c0caf5", line_no="#3b4261", line_no_active="#8089b3",
          ansi=["#414868", "#f7768e", "#73daca", "#e0af68", "#7aa2f7", "#bb9af7", "#7dcfff", "#8089b3", "#414868", "#f7768e", "#73daca", "#e0af68", "#7aa2f7", "#bb9af7", "#7dcfff", "#a9b1d6"],
          code=dict(comment="#5f6996", string="#9ece6a", number="#ff9e64", constant="#ff9e64", keyword="#bb9af7", operator="#89ddff", escape="#89ddff", function="#7aa2f7",
                    type="#2ac3de", variable="#c0caf5", parameter="#e0af68", punctuation="#9abdf5", decorator="#bb9af7", tag="#f7768e", attribute="#bb9af7", property="#73daca",
                    heading="#89ddff", link="#73daca", inserted="#449dab", deleted="#f7768e", changed="#6183bb"),
          brackets=["#698cd6", "#68b3de", "#9a7ecc"],
          marks=dict(added="#449dab", untracked="#449dab", modified="#6183bb", deleted="#914c54", renamed="#449dab", conflict="#e0af68cc")),
    theme("Catppuccin Mocha", "catppuccin-mocha", "dark", "Catppuccin",
          ground="#11111b", tabs="#181825", sidebar="#181825", surface="#181825", editor="#1e1e2e", raised="#313244", hover="#3a3c50", pressed="#45475a",
          border_subtle="#313244", border="#45475a", text="#cdd6f4", text2="#bac2de", muted="#9399b2", accent="#cba6f7", accent_hover="#d9bdf9",
          success="#a6e3a1", warning="#f9e2af", danger="#f38ba8", editor_fg="#cdd6f4", line="#2a2b3c", cursor="#f5e0dc", line_no="#7f849c", line_no_active="#b4befe",
          ansi=["#45475a", "#f38ba8", "#a6e3a1", "#f9e2af", "#89b4fa", "#f5c2e7", "#94e2d5", "#bac2de", "#585b70", "#f38ba8", "#a6e3a1", "#f9e2af", "#89b4fa", "#f5c2e7", "#94e2d5", "#a6adc8"],
          code=dict(comment="#9399b2", string="#a6e3a1", number="#fab387", constant="#fab387", keyword="#cba6f7", operator="#89dceb", escape="#f5c2e7", function="#89b4fa",
                    type="#f9e2af", variable="#cdd6f4", parameter="#eba0ac", punctuation="#9399b2", decorator="#fab387", tag="#89b4fa", attribute="#f9e2af", property="#b4befe",
                    heading="#f38ba8", link="#89b4fa", inserted="#a6e3a1", deleted="#f38ba8", changed="#f9e2af"),
          brackets=["#f38ba8", "#fab387", "#f9e2af"],
          marks=dict(added="#a6e3a1", untracked="#a6e3a1", modified="#f9e2af", deleted="#f38ba8", renamed="#89b4fa", conflict="#cba6f7")),
    theme("Catppuccin Latte", "catppuccin-latte", "light", "Catppuccin",
          ground="#dce0e8", tabs="#e6e9ef", sidebar="#e6e9ef", surface="#e6e9ef", editor="#eff1f5", raised="#ccd0da", hover="#bcc0cc", pressed="#acb0be",
          border_subtle="#ccd0da", border="#bcc0cc", text="#4c4f69", text2="#5c5f77", muted="#6c6f85", accent="#8839ef", accent_hover="#7527e0",
          success="#40a02b", warning="#df8e1d", danger="#d20f39", editor_fg="#4c4f69", line="#e3e5ec", cursor="#dc8a78", line_no="#8c8fa1", line_no_active="#7287fd",
          ansi=["#5c5f77", "#d20f39", "#40a02b", "#df8e1d", "#1e66f5", "#ea76cb", "#179299", "#acb0be", "#6c6f85", "#d20f39", "#40a02b", "#df8e1d", "#1e66f5", "#ea76cb", "#179299", "#bcc0cc"],
          code=dict(comment="#7c7f93", string="#40a02b", number="#fe640b", constant="#fe640b", keyword="#8839ef", operator="#04a5e5", escape="#ea76cb", function="#1e66f5",
                    type="#df8e1d", variable="#4c4f69", parameter="#e64553", punctuation="#7c7f93", decorator="#fe640b", tag="#1e66f5", attribute="#df8e1d", property="#7287fd",
                    heading="#d20f39", link="#1e66f5", inserted="#40a02b", deleted="#d20f39", changed="#df8e1d"),
          brackets=["#d20f39", "#fe640b", "#df8e1d"], selection_alpha="33",
          marks=dict(added="#40a02b", untracked="#40a02b", modified="#df8e1d", deleted="#d20f39", renamed="#1e66f5", conflict="#8839ef")),
    theme("Night Owl", "night-owl", "dark", "Night Owl",
          ground="#011627", tabs="#011627", sidebar="#011627", surface="#011627", editor="#011627", raised="#0b253a", hover="#0e293f", pressed="#1d3b53",
          border_subtle="#122d42", border="#1d3b53", text="#d6deeb", text2="#89a4bb", muted="#5f7e97", accent="#7e57c2", accent_hover="#9070d0",
          success="#22da6e", warning="#ecc48d", danger="#ef5350", editor_fg="#d6deeb", line="#072435", cursor="#80a4c2", line_no="#4b6479", line_no_active="#c5e4fd",
          ansi=["#1d3b53", "#ef5350", "#22da6e", "#c5e478", "#82aaff", "#c792ea", "#21c7a8", "#ffffff", "#575656", "#ef5350", "#22da6e", "#ffeb95", "#82aaff", "#c792ea", "#7fdbca", "#ffffff"],
          code=dict(comment="#637777", string="#ecc48d", number="#f78c6c", constant="#82aaff", keyword=("#c792ea", "italic"), storage="#c792ea", operator="#7fdbca", escape="#f78c6c",
                    function="#82aaff", type="#ffcb8b", variable="#d6deeb", parameter="#d7dbe0", punctuation="#d6deeb", decorator="#c5e478", tag="#caece6",
                    attribute=("#c5e478", "italic"), property="#7fdbca", heading="#82b1ff", link="#82aaff", inserted="#addb67", deleted="#ef5350", changed="#a2bffc"),
          brackets=["#c792ea", "#82aaff", "#7fdbca"],
          marks=dict(added="#c5e478", untracked="#c5e478", modified="#a2bffc", deleted="#ef535090", renamed="#a2bffc", conflict="#ffeb95cc")),
    theme("Solarized Dark", "solarized-dark", "dark", "Solarized",
          ground="#00212b", tabs="#00212b", sidebar="#00212b", surface="#002b36", editor="#002b36", raised="#073642", hover="#0a4250", pressed="#0f4f5f",
          border_subtle="#073642", border="#1c4a57", text="#93a1a1", text2="#839496", muted="#586e75", accent="#268bd2", accent_hover="#4ca2df",
          success="#859900", warning="#b58900", danger="#dc322f", editor_fg="#839496", line="#073642", cursor="#93a1a1", line_no="#586e75", line_no_active="#93a1a1",
          ansi=["#073642", "#dc322f", "#859900", "#b58900", "#268bd2", "#d33682", "#2aa198", "#eee8d5", "#586e75", "#cb4b16", "#586e75", "#657b83", "#839496", "#6c71c4", "#93a1a1", "#fdf6e3"],
          code=dict(comment="#586e75", string="#2aa198", number="#d33682", constant="#b58900", keyword="#859900", operator="#859900", escape="#cb4b16", function="#268bd2",
                    type="#cb4b16", variable="#839496", punctuation="#839496", decorator="#6c71c4", tag="#268bd2", attribute="#93a1a1", property="#268bd2", heading="#268bd2",
                    link="#6c71c4", inserted="#859900", deleted="#dc322f", changed="#b58900"),
          brackets=["#b58900", "#6c71c4", "#2aa198"],
          marks=dict(added="#859900", untracked="#859900", modified="#b58900", deleted="#dc322f", renamed="#2aa198", conflict="#d33682")),
    theme("Solarized Light", "solarized-light", "light", "Solarized",
          ground="#eee8d5", tabs="#eee8d5", sidebar="#eee8d5", surface="#fdf6e3", editor="#fdf6e3", raised="#eee8d5", hover="#e4dec9", pressed="#d9d2bc",
          border_subtle="#eee8d5", border="#d3cbb7", text="#586e75", text2="#657b83", muted="#93a1a1", accent="#268bd2", accent_hover="#1f78b8",
          success="#859900", warning="#b58900", danger="#dc322f", editor_fg="#586e75", line="#eee8d5", cursor="#657b83", line_no="#93a1a1", line_no_active="#586e75",
          ansi=["#073642", "#dc322f", "#859900", "#b58900", "#268bd2", "#d33682", "#2aa198", "#eee8d5", "#002b36", "#cb4b16", "#586e75", "#657b83", "#839496", "#6c71c4", "#93a1a1", "#fdf6e3"],
          code=dict(comment="#93a1a1", string="#2aa198", number="#d33682", constant="#b58900", keyword="#859900", operator="#859900", escape="#cb4b16", function="#268bd2",
                    type="#cb4b16", variable="#657b83", punctuation="#657b83", decorator="#6c71c4", tag="#268bd2", attribute="#586e75", property="#268bd2", heading="#268bd2",
                    link="#6c71c4", inserted="#859900", deleted="#dc322f", changed="#b58900"),
          brackets=["#b58900", "#6c71c4", "#2aa198"], selection_alpha="33",
          marks=dict(added="#859900", untracked="#859900", modified="#b58900", deleted="#dc322f", renamed="#2aa198", conflict="#d33682")),
    theme("Gruvbox Dark", "gruvbox-dark", "dark", "Gruvbox",
          ground="#1d2021", tabs="#1d2021", sidebar="#1d2021", surface="#282828", editor="#282828", raised="#3c3836", hover="#45403d", pressed="#504945",
          border_subtle="#3c3836", border="#504945", text="#ebdbb2", text2="#d5c4a1", muted="#a89984", accent="#fabd2f", accent_hover="#fcd266",
          success="#b8bb26", warning="#fe8019", danger="#fb4934", editor_fg="#ebdbb2", line="#32302f", cursor="#ebdbb2", line_no="#7c6f64", line_no_active="#d5c4a1",
          ansi=["#3c3836", "#cc241d", "#98971a", "#d79921", "#458588", "#b16286", "#689d6a", "#a89984", "#928374", "#fb4934", "#b8bb26", "#fabd2f", "#83a598", "#d3869b", "#8ec07c", "#ebdbb2"],
          code=dict(comment="#928374", string="#b8bb26", number="#d3869b", constant="#d3869b", keyword="#fb4934", storage="#fe8019", operator="#ebdbb2", escape="#fe8019",
                    function="#b8bb26", type="#fabd2f", variable="#83a598", punctuation="#a89984", decorator="#8ec07c", tag="#8ec07c", attribute="#fabd2f", property="#83a598",
                    heading="#b8bb26", link="#83a598", inserted="#b8bb26", deleted="#fb4934", changed="#8ec07c"),
          brackets=["#fabd2f", "#d3869b", "#83a598"],
          marks=dict(added="#98971a", untracked="#98971a", modified="#d79921", deleted="#cc241d", renamed="#689d6a", conflict="#b16286")),
    theme("Gruvbox Light", "gruvbox-light", "light", "Gruvbox",
          ground="#ebdbb2", tabs="#ebdbb2", sidebar="#f2e5bc", surface="#fbf1c7", editor="#fbf1c7", raised="#ebdbb2", hover="#e0cfa9", pressed="#d5c4a1",
          border_subtle="#ebdbb2", border="#d5c4a1", text="#3c3836", text2="#504945", muted="#7c6f64", accent="#b57614", accent_hover="#9d6510",
          success="#79740e", warning="#af3a03", danger="#9d0006", editor_fg="#3c3836", line="#f2e5bc", cursor="#3c3836", line_no="#a89984", line_no_active="#504945",
          ansi=["#3c3836", "#cc241d", "#98971a", "#d79921", "#458588", "#b16286", "#689d6a", "#7c6f64", "#928374", "#9d0006", "#79740e", "#b57614", "#076678", "#8f3f71", "#427b58", "#3c3836"],
          code=dict(comment="#928374", string="#79740e", number="#8f3f71", constant="#8f3f71", keyword="#9d0006", storage="#af3a03", operator="#3c3836", escape="#af3a03",
                    function="#79740e", type="#b57614", variable="#076678", punctuation="#7c6f64", decorator="#427b58", tag="#427b58", attribute="#b57614", property="#076678",
                    heading="#79740e", link="#076678", inserted="#79740e", deleted="#9d0006", changed="#427b58"),
          brackets=["#b57614", "#8f3f71", "#076678"], selection_alpha="33",
          marks=dict(added="#79740e", untracked="#79740e", modified="#b57614", deleted="#9d0006", renamed="#427b58", conflict="#8f3f71")),
    theme("Rosé Pine", "rose-pine", "dark", "Rosé Pine",
          ground="#191724", tabs="#191724", sidebar="#191724", surface="#1f1d2e", editor="#191724", raised="#26233a", hover="#302d41", pressed="#403d52",
          border_subtle="#26233a", border="#403d52", text="#e0def4", text2="#908caa", muted="#6e6a86", accent="#ebbcba", accent_hover="#f0cecc",
          success="#9ccfd8", warning="#f6c177", danger="#eb6f92", editor_fg="#e0def4", line="#21202e", cursor="#e0def4", line_no="#6e6a86", line_no_active="#e0def4",
          ansi=["#26233a", "#eb6f92", "#31748f", "#f6c177", "#9ccfd8", "#c4a7e7", "#ebbcba", "#e0def4", "#6e6a86", "#eb6f92", "#31748f", "#f6c177", "#9ccfd8", "#c4a7e7", "#ebbcba", "#e0def4"],
          code=dict(comment="#6e6a86", string="#f6c177", number="#ebbcba", constant="#ebbcba", keyword="#31748f", operator="#908caa", escape="#eb6f92", function="#ebbcba",
                    type="#9ccfd8", variable="#e0def4", parameter=("#c4a7e7", "italic"), punctuation="#908caa", decorator="#c4a7e7", tag="#9ccfd8", attribute=("#c4a7e7", "italic"),
                    property="#9ccfd8", heading="#c4a7e7", link="#c4a7e7", inserted="#9ccfd8", deleted="#eb6f92", changed="#ebbcba"),
          brackets=["#c4a7e7", "#9ccfd8", "#f6c177"],
          marks=dict(added="#9ccfd8", untracked="#f6c177", modified="#ebbcba", deleted="#eb6f92", renamed="#31748f", conflict="#eb6f92")),
    theme("Rosé Pine Dawn", "rose-pine-dawn", "light", "Rosé Pine",
          ground="#faf4ed", tabs="#faf4ed", sidebar="#faf4ed", surface="#fffaf3", editor="#faf4ed", raised="#f2e9e1", hover="#eaddd2", pressed="#dfdad9",
          border_subtle="#f2e9e1", border="#dfdad9", text="#464261", text2="#797593", muted="#9893a5", accent="#d7827e", accent_hover="#c46e6a",
          success="#56949f", warning="#ea9d34", danger="#b4637a", editor_fg="#464261", line="#f4ede8", cursor="#464261", line_no="#9893a5", line_no_active="#464261",
          ansi=["#464261", "#b4637a", "#286983", "#ea9d34", "#56949f", "#907aa9", "#d7827e", "#9893a5", "#797593", "#b4637a", "#286983", "#ea9d34", "#56949f", "#907aa9", "#d7827e", "#464261"],
          code=dict(comment="#9893a5", string="#ea9d34", number="#d7827e", constant="#d7827e", keyword="#286983", operator="#797593", escape="#b4637a", function="#d7827e",
                    type="#56949f", variable="#464261", parameter=("#907aa9", "italic"), punctuation="#797593", decorator="#907aa9", tag="#56949f", attribute=("#907aa9", "italic"),
                    property="#56949f", heading="#907aa9", link="#907aa9", inserted="#56949f", deleted="#b4637a", changed="#d7827e"),
          brackets=["#907aa9", "#56949f", "#ea9d34"], selection_alpha="33",
          marks=dict(added="#56949f", untracked="#ea9d34", modified="#d7827e", deleted="#b4637a", renamed="#286983", conflict="#b4637a")),
]


def main():
    check = "--check" in sys.argv[1:]
    moved, differs = [], []
    for t in THEMES:
        text = write(t, build(t, moved))
        path = os.path.join(OUT, t["file"] + ".json")
        if check:
            if not os.path.exists(path) or open(path, encoding="utf-8").read() != text:
                differs.append(t["file"] + ".json")
        else:
            with open(path, "w", encoding="utf-8", newline="\n") as out:
                out.write(text)
    if not check:
        for line in moved:
            print("moved for readability:", line)
    if differs:
        sys.exit("not what make.py writes: " + ", ".join(differs))
    print(f"{len(THEMES)} themes {'match' if check else 'written'}")


if __name__ == "__main__":
    main()
