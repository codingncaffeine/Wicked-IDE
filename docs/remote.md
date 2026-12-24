# Working in a folder somewhere else

Wicked can open a folder on another machine over SSH, or a folder inside a running podman or docker container. Choose
**File > Open Folder over SSH...** or **File > Open Folder in a Container...**, pick the host or container, and then pick
the folder.

The terminal, language servers, Git, tasks, the tests in the Testing panel, the debugger, and the commands the assistant
runs all run on the other side. The status bar shows where you are, and it turns red if the connection is lost.

## What the other side needs

Wicked doesn't install anything there. It needs `sh`, `find`, `stat`, `tar` and `cksum`, which nearly every Linux
system and container image already has. Language servers, Git, debuggers and test tools such as pytest or cargo have to be
installed on the other side if you want to use them there. A project's own tools are used when it has them, for example the
pytest in its `.venv` folder.

SSH uses the `ssh` program and the configuration on your PC, so your keys and the hosts in `~/.ssh/config` work as
usual. On Linux, Wicked asks for a password or passphrase in its own window when SSH needs one. On Windows, use a key.

## How files are kept in step

Wicked keeps a copy of the folder on your PC, so opening, searching and indexing files is as fast as in a local folder.

- When you save a file, it's sent right away. Changes made on the other side arrive within a few seconds.
- If a file was changed on both sides, Wicked doesn't overwrite either version. It asks you which one to keep, and you can
  compare them first.
- If the connection drops, you can keep editing. Your saved changes are sent when the connection comes back.
- Folders ignored by `.gitignore`, `node_modules` and similar folders, symbolic links, and files over 16 MB aren't copied.
- A folder can have up to 60,000 files. If yours has more, open a smaller folder inside it.

## Debugging

The debugger runs on the other side, next to the program, so it has to be installed there:

- C, C++ and Rust: `gdb` 14 or newer, or `lldb-dap`.
- C#: `netcoredbg`.
- Python: the `debugpy` module (`python3 -m pip install debugpy`).

Debug Current File and the configurations in launch.json work the way they do in a local folder. A compiled program is built
on the other side first, and a program that needs a terminal gets one there.

## What doesn't work there yet

- Debugging JavaScript and TypeScript, and `lldb` (CodeLLDB) configurations. These debuggers listen on a network port of the
  machine they run on, which Wicked can't reach yet. For native programs, use a `gdb` or `lldb-dap` configuration.
- Coding agents that you installed on your PC, because they would run their commands on your PC. The assistant works with
  your local models.
- Git can't ask for a password in Wicked's window. If a push needs one, run it in the terminal.
