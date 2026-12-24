The fourth preview of Wicked IDE. The agent can plan before it acts and undo what it did, the catalog has newer models,
folders can live on other machines, and there is a new default theme. Many of the fixes came from using Wicked side by
side with other editors on the same projects.

## Downloads

- **Linux:** `WickedIDE-0.0.7-x86_64.AppImage` (one file for any current distro: make it executable and run it),
  `wicked-ide_0.0.7_amd64.deb` (Debian 12+, Ubuntu 22.04+), `wicked-ide-bin` from the AUR, or
  `WickedIDE-0.0.7-linux-x64.tar.gz` (unpack anywhere, run `./wicked`).
- **Windows:** `WickedIDE-0.0.7-win-x64.zip` (Windows 10 1809 or newer / Windows 11, 64-bit): unzip anywhere and run
  `wicked.exe`. Nothing is installed.

Everything is self-contained: .NET ships inside.

## If you have an NVIDIA graphics card, update to this version

The engine project renamed its CUDA builds. Wicked 0.0.6 looks for the old name, doesn't find it, and offers the
Vulkan build as an engine update instead. Nothing breaks, but models run slower. If you already accepted that update,
install 0.0.7 and check for an engine update in Settings > Runtime: it will offer the CUDA build again. This version
reads the build names from each release, so a rename can't cause this again.

## What's new

- **New models.** Muse Glimmer 1.5 30B, Qwen4 35B-A3B, Inkling 2 Mini, Qwen3.5 9B and 4B, and Mellum2.1 12B-A2.5B
  Thinking are in the catalog. Each one was loaded on a real engine, asked to call a tool, and asked a question before
  it went in. The three newest need a newer engine than the one from October, and Wicked updates the engine first when
  you install one of them.
- **Plan mode.** With the Plan chip on, the agent only reads your project and answers with a plan. Run this plan lets
  it carry the plan out.
- **Undo all.** One click takes back every file change an agent reply made. An agent's turn also keeps its steps and
  what it read when Wicked restarts.
- **Saved prompts, skills and command rules.** Send a saved prompt with `/name`, keep instructions the agent reads when
  the work calls for them, and say in your settings which commands it may run without asking and which it may never
  run. They are all plain files, described in `docs/assistant.md`.
- **The agent finds code from a plain question.** With the small code search model installed, Wicked indexes the open
  project in the background. The model runs on the processor, so it never takes the chat model's place.
- **Next-edit suggestions.** With a next-edit model installed, Wicked suggests the change that follows from your last
  one. Tab goes to the suggestion, and Tab again accepts it.
- **Other coding agents in the chat.** Command-line coding agents you already have installed are listed in the model
  menu. Their steps and questions appear in the chat, and Undo all works for what they changed.
- **Folders over SSH and in containers.** Two new commands in the File menu open a folder on another machine or in a
  running podman or docker container. The terminal, language servers, Git, tasks and the agent's commands run there, and
  nothing is installed on the other side.
- **A new default theme, and themes from elsewhere.** Wicked starts in a Nordic theme with a light twin, and every part
  of the window now follows the theme. You can import VS Code, Firefox and Chrome themes.
- **Extensions from Open VSX.** The Extensions panel installs the parts of a VS Code extension that aren't code: themes,
  grammars, snippets, key bindings and setting defaults, from Open VSX or from a `.vsix` file.
- **Debugging and code help without setup.** The Debug button builds and starts C#, C, C++ and Rust programs instead of
  stopping at a launch.json, and offers to install a missing debugger. A file whose language has no server yet gets an
  offer in the footer to install it.
- **Merge conflicts in the editor.** Each conflict is marked, with Accept Current, Accept Incoming, Accept Both and
  Compare on the line that opens it.
- **A model picker you can find.** The chat has a labeled model box across the top, installed models come first on the
  Models page, and each installed model shows the speed it has really answered at on your PC.
- **You choose how much graphics memory stays free.** Settings > Models shows the recommended amount for your card and
  uses it until you pick another one.
- **Smaller additions.** Search across past chats, hand a failed terminal command to the assistant, an optional web
  lookup for the agent (off by default), a Think chip for models that can reason first, symbols in the breadcrumbs,
  clickable file names in the Output panel, more stash commands, and an AppImage for Linux.
- **The model engine only answers Wicked.** The engine Wicked starts now requires a key that is created for that run, so
  other programs on your PC and pages in your web browser can't use your models through its port. The local API in
  Settings > Server is unchanged: it has always had its own keys.

## Fixes

- Unsaved text kept from an earlier window could come back on top of a file that had been saved again since then, and
  the next save replaced the newer work. Wicked now warns you, and saving asks first and offers to compare the two.
- A model slightly too big for the graphics card loaded with a 4,096-token context, which an agent fills within a few
  steps. Models now load with at least the context their card promises.
- When a reply was cut off in the middle of a tool call, the agent ran the half-written call and the conversation then
  failed. A cut-off reply now stops the turn and says why.
- Before the context fills up, the agent drops its oldest tool output and tells the model it can ask for it again.
- A model could be missing from the list of models right after it was installed.
- JavaScript and TypeScript code help didn't start with the newest TypeScript, and C# code help couldn't be set up on a
  PC with only the .NET 10 SDK.
- A Python program printed nothing until it ended while it was being debugged, and couldn't read input. It now runs in
  the Terminal panel.
- F5 on a C or C++ program compiled only the open file. It now builds every source file in the folder.
- Opening a folder brings back its tabs and unsaved text however the folder was opened, and in the order they were in.
- A key binding's `when` clause is now applied, and the Keyboard Shortcuts editor keeps the comments in
  keybindings.json.
- Suggestions no longer appear inside comments, strings and prose.
- The first window fits the screen on Wayland.
- British spellings in the window and the docs are now American. Key bindings and command-line flags that used the old
  spellings keep working.

## Known limits

- This is still an early preview: expect rough edges, and please report them on the issue tracker.
- The debugger and the Testing panel don't work yet in a folder opened over SSH or in a container.
- Extensions that run code aren't supported, only the parts listed above.
- After a restart, split editors, pinned tabs and open comparisons aren't restored.
- Run and Debug compile a C or C++ folder's sources themselves and don't use a project's Makefile or CMake targets yet.
- Qwen4 35B-A3B is a 30 to 35 GB download and needs a lot of memory.
- Inkling 2 Mini's own model card warns that it can reason in circles and act without asking. Review what it does.
- Agent mode needs a model that can call tools; the recommended chat models can.
