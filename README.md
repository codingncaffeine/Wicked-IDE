<p align="center"><img src="docs/images/banner.png" alt="Wicked IDE: your models, your machine, your flow" width="100%"></p>

A code editor built around local AI models. Wicked finds the models that fit your PC, downloads them, keeps them up to
date, and puts them to work in a full editor: completions as you type, a chat that knows your project, and edits you
review before they land. Everything runs on your machine.

> **Status: early preview.** Expect rough edges, and please report them on the issue tracker.

## Download

From the [releases page](https://github.com/codingncaffeine/Wicked-IDE/releases/latest):

- **Linux:** the `.AppImage` (one file for any current distro: make it executable and run it), the `.deb` for Debian
  and Ubuntu, `wicked-ide-bin` from the AUR, or the `.tar.gz` (unpack anywhere, run `./wicked`).
- **Windows 10/11 (64-bit):** the `.zip`; unzip anywhere and run `wicked.exe`.

.NET ships inside every download. Models and the engine that runs them are downloaded when you choose to install one.

## What it does

- **Models that fit, kept current.** Two or three recommendations for your hardware, one-click installs, verified
  downloads that resume, and a notice in the footer when a newer upload or a better model for your PC is out.
- **A real editor.** Tabs and splits, a command palette, multi-cursor editing, language servers, Git, a terminal,
  debugging and tasks.
- **An assistant that uses your models.** Completions as you type, chat with your project as context, and an agent
  that plans first if you want, asks before it changes anything, and can undo a whole reply. Saved prompts, skills and
  command rules are plain files: see [docs/assistant.md](docs/assistant.md).
- **Folders on other machines.** Open a folder over SSH or in a container. The terminal, language servers, Git, tests, the
  debugger and the assistant's commands run there: see [docs/remote.md](docs/remote.md).
- **A local API.** Other tools (VS Code extensions, scripts) can use the models Wicked manages.
- **Yours to restyle.** Built-in themes that include the palettes you know from other editors (GitHub, One Dark,
  Dracula, Tokyo Night, Catppuccin, Gruvbox, Solarized and more), VS Code themes, grammars and snippets installed from
  Open VSX, and for those who want it, themes and styles written as code.

## Building (Linux first; Windows works too)

Requires the .NET 10 SDK.

```sh
dotnet build Wicked.slnx -c Release
dotnet test tests/Wicked.Tests -c Release
dotnet run --project src/Wicked.App -c Release      # the window
dotnet run --project src/Wicked.Daemon -c Release   # the daemon, wickedd
```

`WICKED_HOME=/some/folder` keeps every setting, model and log under that folder instead of your usual profile.

## License

GPL-3.0-or-later; see `LICENSE`. Third-party works are listed in `THIRD-PARTY-NOTICES.md`.
