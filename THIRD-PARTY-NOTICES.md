# Third-party notices

Wicked IDE is licensed under the GNU General Public License version 3 or later (see `LICENSE`). It includes or is built
from the following works under their own licences.

## Lucide icons

The line icons in `src/Wicked.App/Themes/Icons.axaml` are converted from Lucide 1.60.0 (`lucide-static`) by
`tools/icons/lucide-to-axaml.mjs`. https://lucide.dev

```
ISC License

Copyright (c) 2026 Lucide Icons and Contributors

Permission to use, copy, modify, and/or distribute this software for any
purpose with or without fee is hereby granted, provided that the above
copyright notice and this permission notice appear in all copies.

THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES
WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF
MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR
ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES
WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN
ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF
OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.

---

The following Lucide icons are derived from the Feather project:

airplay, alert-circle, alert-octagon, alert-triangle, aperture, arrow-down-circle, arrow-down-left, arrow-down-right, arrow-down, arrow-left-circle, arrow-left, arrow-right-circle, arrow-right, arrow-up-circle, arrow-up-left, arrow-up-right, arrow-up, at-sign, calendar, cast, check, chevron-down, chevron-left, chevron-right, chevron-up, chevrons-down, chevrons-left, chevrons-right, chevrons-up, circle, clipboard, clock, code, columns, command, compass, corner-down-left, corner-down-right, corner-left-down, corner-left-up, corner-right-down, corner-right-up, corner-up-left, corner-up-right, crosshair, database, divide-circle, divide-square, dollar-sign, download, external-link, feather, frown, hash, headphones, help-circle, info, italic, key, layout, life-buoy, link-2, link, loader, lock, log-in, log-out, maximize, meh, minimize, minimize-2, minus-circle, minus-square, minus, monitor, moon, more-horizontal, more-vertical, move, music, navigation-2, navigation, octagon, pause-circle, percent, plus-circle, plus-square, plus, power, radio, rss, search, server, share, shopping-bag, sidebar, smartphone, smile, square, table-2, tablet, target, terminal, trash-2, trash, triangle, tv, type, upload, x-circle, x-octagon, x-square, x, zoom-in, zoom-out

The MIT License (MIT) (for the icons listed above)

Copyright (c) 2013-present Cole Bemis

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Inter

The interface font is Inter, through the `Avalonia.Fonts.Inter` package, under the SIL Open Font License 1.1.
https://rsms.me/inter

## JetBrains Mono

The editor's default font, `src/Wicked.Editor/Fonts/JetBrainsMono-*.ttf`, is JetBrains Mono 2.304, under the SIL Open
Font License 1.1 (the full text is `src/Wicked.Editor/Fonts/JetBrainsMono-OFL.txt`). https://www.jetbrains.com/lp/mono/

## TextMateSharp and its grammars

Syntax highlighting uses TextMateSharp and TextMateSharp.Grammars (MIT), which bundle the TextMate grammars, language
configurations and color themes of Visual Studio Code's built-in extensions (MIT, Microsoft Corporation).
https://github.com/danipen/TextMateSharp

## The Nord color palette

The built-in Nordic and Nordic Light themes (`src/Wicked.App/Themes/Builtin/nordic*.json`) take their sixteen base
colors from the Nord palette (MIT, Sven Greb and Arctic Ice Studio). https://www.nordtheme.com

## The color palettes of other built-in themes

The built-in themes listed here take their colors from palettes that their authors publish under the MIT license. The
theme files themselves are Wicked's own, written by `tools/themes/make.py`. A few interface colors are adjusted so
that text stays readable; the colors of the code are the palette's.

- GitHub Dark and GitHub Light: the Primer colors of the GitHub theme for Visual Studio Code (MIT, GitHub Inc.).
  https://github.com/primer/github-vscode-theme
- One Dark: Atom's One Dark (MIT, GitHub Inc.) as carried on by One Dark Pro (MIT, Binaryify).
  https://github.com/Binaryify/OneDark-Pro
- Dracula (MIT, Dracula Theme). https://draculatheme.com
- Monokai: the colors of the Monokai theme built into Visual Studio Code (MIT, Microsoft Corporation). The Monokai
  palette is by Wimer Hazenberg.
- Ayu Dark, Ayu Mirage and Ayu Light (MIT, Ike Ku and the Ayu contributors). https://github.com/ayu-theme
- Tokyo Night and Tokyo Night Storm (MIT, enkia). https://github.com/tokyo-night/tokyo-night-vscode-theme
- Catppuccin Mocha and Catppuccin Latte (MIT, Catppuccin). https://github.com/catppuccin/palette
- Night Owl (MIT, Sarah Drasner). https://github.com/sdras/night-owl-vscode-theme
- Solarized Dark and Solarized Light (MIT, Ethan Schoonover). https://ethanschoonover.com/solarized
- Gruvbox Dark and Gruvbox Light (MIT/X11, Pavel Pertsev). https://github.com/morhetz/gruvbox
- Rosé Pine and Rosé Pine Dawn (MIT, Rosé Pine). https://rosepinetheme.com

## SkiaSharp and HarfBuzzSharp

Text is shaped with HarfBuzzSharp and drawn with SkiaSharp (both MIT, .NET Foundation and contributors).

## Markdig

The Assistant panel reads the Markdown of a model's reply with Markdig (BSD 2-Clause, Alexandre Mutel).
https://github.com/xoofx/markdig

```
Copyright (c) Alexandre Mutel. All rights reserved.

Redistribution and use in source and binary forms, with or without modification, are permitted provided that the
following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following
   disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following
   disclaimer in the documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY,
WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF
THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## Roslyn

init.csx, the user's startup script, runs on the C# scripting API of Roslyn
(Microsoft.CodeAnalysis, MIT, .NET Foundation and contributors). https://github.com/dotnet/roslyn

```
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```
