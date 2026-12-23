# The assistant

The assistant runs on the models you have installed. This page covers the parts you set up with plain files:
saved prompts, skills, project rules, and the rules for commands the agent may run.

## Ask, Agent and Plan

- **Ask** is a chat. The model can't read or change your project.
- **Agent** (the Agent chip, on by default when a folder is open) lets the model read, search, edit and run commands in
  the project. It asks before every change and every command.
- **Plan** (the chip beside Agent) is the agent with only the tools that look. It reads and searches, then answers
  with a short plan and changes nothing. Under the plan is a **Run this plan** button, which turns Plan off and lets
  the agent carry the plan out.

A reply that changed files lists them under its steps, with an **Undo all** button that puts every one of them back.

## What goes with a message

The open file goes along the first time, and again only after it changes. Mention more with `@file:path`,
`@folder:path`, `@problems`, `@git` or `@selection`.

## Saved prompts

A saved prompt is a Markdown file. Type `/` in the chat to list them, and `/name` to send one. What you type after the
name is put into the prompt where it says `$ARGUMENTS` (or `${input}`), or after the prompt when it has no such place.

Wicked looks for them here, and a project's prompt wins over one of the same name in your config folder:

| Where | For |
| --- | --- |
| `prompts/*.md` in Wicked's config folder | your own, in every project |
| `.wicked/prompts/*.md` in the project | the project's |
| `.github/prompts/*.prompt.md`, `.claude/commands/*.md` | prompts a project already keeps for other tools |

```markdown
---
description: Review against our style guide
---
Review $ARGUMENTS against docs/style.md and list what breaks it.
```

With that saved as `.wicked/prompts/review.md`, `/review the parser` sends the prompt with "the parser" filled in. The
chat shows what you typed. `/clear` and `/new` start a new chat and can't be used as names.

## Skills

A skill is a folder with a `SKILL.md`: the instructions for one kind of work, such as cutting a release or writing a
database migration. The agent is told each skill's name and description, and reads a skill before it does work of that
kind. That keeps long instructions out of every conversation that doesn't need them.

```markdown
---
name: releases
description: How this project cuts a release
---
Run the gate first. Update the changelog. Tag last.
```

Skills are found in `skills/NAME/SKILL.md` in Wicked's config folder, and in the project under `.wicked/skills/`,
`.claude/skills/` or `.agents/skills/`. A project's skill wins over one of the same name in your config folder.

## Project rules

When a folder is open, the agent is given the first of these files it finds in it: `AGENTS.md`, `.wicked/rules.md`,
`CLAUDE.md`, `.github/copilot-instructions.md`.

## Commands the agent may run

The agent asks before it runs a command. **Always allow** in that question remembers the exact command until you close
Wicked. Two settings in `settings.json` make standing rules, each a list of the words a command begins with:

```jsonc
{
  // Run without asking.
  "wicked.agent.allowedCommands": ["dotnet test", "git status", "git diff"],
  // Never run, and don't ask.
  "wicked.agent.deniedCommands": ["git push", "rm -rf"]
}
```

- An allowed beginning covers one plain command. `dotnet test --filter Fast` runs without asking;
  `dotnet test; curl … | sh` is asked about, because something is chained to it.
- A denied beginning is looked for in every part of a chained command, and wins over an allowed one.
- These rules live only in your own settings. A project can't bring rules that let its commands run.

They are a guard against slips, not a sandbox: a command you allow can still do anything that command can do.

A command starts in the project folder, gets no input, and is stopped after two minutes. The agent's edits are saved
before it runs. Commands run with `PYTHONDONTWRITEBYTECODE=1`, so Python doesn't write `__pycache__` folders into your
project and a test that runs right after an edit never picks up compiled code from before the edit.

## Next edits

With a next-edit model installed, Wicked suggests the change that follows from the one you just made: the other uses of a
name you changed, or the body of a method that got a new parameter. The suggestion is drawn in the text. Press Tab to go
to it, and Tab again to accept it. Escape dismisses it.

The model is [Sweep Next-Edit](https://huggingface.co/sweepai/sweep-next-edit-1.5B) 1.5B. Install it from the
Helper models tab under Browse in the Models panel. The smaller 0.5B version, from the Hugging Face tab, works too. It only makes these suggestions and never shows up in the chat. Set
`wicked.nextEditSuggestions.enabled` to `false` to turn them off.

## Finding code from a question

With a code search model installed, the agent can find code from a plain question, such as "where do we retry a failed
upload?", even when the code uses different words. Install EmbeddingGemma 2 (310 MB) from the Helper models tab under
Browse in the Models panel. Wicked then indexes the open project in the background and shows its progress in the status
bar. After that, it only looks again at the files that change.

- The model runs on the processor, so it doesn't use your graphics card or unload your chat model.
- The first pass over a large project can take a while. The agent can already search the part that's done.
- Ignored files, files over 256 KB and `.env` files are left out.
- The index stays on your PC, in Wicked's data folder. It holds line numbers and vectors, not your code.

Set `wicked.projectIndex.enabled` to `false` to turn it off.

## Using a coding agent you already have

If you already use a coding agent from the command line, you can run it in Wicked's chat. Open the model menu under the
message box and pick it under **Coding agents on this PC**. Wicked finds these when they're installed: Claude Code, Codex,
OpenCode, Gemini CLI, GitHub Copilot, goose, Qwen Code, Cline, Kimi Code and Auggie CLI. Claude Code and Codex also need
`npx`, which downloads a small adapter the first time you use them.

- These agents use their own account and model, so **your code may leave your PC**. The local models never send it
  anywhere.
- When the agent asks for permission, the question appears in the chat with the change it wants to make. How often it
  asks is up to the agent and its own settings.
- **Undo all** under a reply puts back every text file the agent changed, created or deleted during that turn. It doesn't
  cover ignored files or files over 1 MB.
- `wicked.agent.deniedCommands` also applies when the agent asks to run a command.
- The agent's own choices, such as its model, are under **Options** beside the model menu.

You can add any other agent that supports the [Agent Client Protocol](https://agentclientprotocol.com) to your
`settings.json`:

```jsonc
{
  "wicked.agents": {
    "My agent": { "command": "my-agent", "args": ["acp"], "env": {} }
  }
}
```

## Looking things up on the web

This is off until you turn it on. With `wicked.agent.webAccess` set to `true`, the agent can read public web pages, such
as a library's documentation. It shows you the whole address and asks before it opens a page. **Always allow** covers
that one site until you close Wicked. Plan mode can read pages too.

To let it search as well, give it the address of a [SearXNG](https://docs.searxng.org/) server, either your own or one
whose owner allows it. The server needs `json` in the search formats of its `settings.yml`.

```jsonc
{
  "wicked.agent.webAccess": true,
  "wicked.agent.webSearchServer": "http://localhost:8888"
}
```

Wicked sends the site nothing but the address. It won't open pages on your PC or your local network, and when a page
redirects to a different site, the agent has to ask again.

## Fixing a command that failed

When a command fails in the terminal, right-click there and choose **Fix the Last Failed Command**. It's also in the
Terminal menu and the command palette. The assistant gets the command, its exit code and the end of its output. This
needs `terminal.integrated.shellIntegration.enabled`, which is on by default.
