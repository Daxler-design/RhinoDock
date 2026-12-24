# Agent tab

The Agent tab connects a coding agent you already have installed. The agent keeps its own sign-in, models, tools, and stored conversations; RhinoDock adds the Rhino context and a review surface.

## Choose an agent

Pick an installed agent from the header switcher. Supported agents: Claude Code, Codex, Cursor, Grok Build, OpenCode, Pi, omp, fx, Hermes Agent, and Antigravity (macOS only). Install and sign in with the agent's own instructions; RhinoDock shows which ones it found, and you can point it at a custom executable.

Capabilities vary by agent, and RhinoDock hides controls an agent does not support. Pi and omp have no approval protocol, so their tools run without asking.

## Work with the agent

- **Context.** The active Script can be attached to a prompt, along with files and images.
- **Streaming.** Replies stream as Markdown. Similar tool activity is grouped into collapsible Trace rows; active and failed work stays visible. Expand rows to inspect diffs, commands, output, and images.
- **Permissions.** Supported agents can ask you to *Allow once*, *Always allow*, or *Reject* file edits and commands. Rhino tools have separate access controls below.
- **Plans.** A plan from plan mode appears as a proposal. Build it with or without asking first, or reply to refine it.
- **Questions.** The agent can ask you multiple-choice or free-text questions.
- **Steering.** Press Enter during a turn to add a message after the current tool call; Cmd/Ctrl+Enter queues it for after the turn.
- **Comments.** Select text to reveal the comment/side-chat toolbar while preserving ordinary copying. Comments retain an anchor to the passage and can be edited before submission. Open a side conversation for a separate question; native harness forks are used where supported.
- **Rewind and Undo.** Rewind a conversation to an earlier prompt and restore files; Undo brings it back. These are bounded conveniences, not a replacement for Git.
- **Models and effort.** Switch model and effort from the composer; Claude Code applies a new effort without restarting.
- **Search.** Ctrl/Cmd+F finds text or jumps through your prompts.

## Conversations

Conversations continue in the background while you use another one or the Script tab. The list shows each one's state: waiting for you, working, unread, or failed. A badge on the Agent tab counts conversations that need you. Titles come from the agent when it names conversations; Codex conversations get one short generated title after the first turn.

## Safety

Rhino enables rhDock tools at startup. Authenticated clients running as your user can read and modify the active document. This access is shared across chats and survives panel closure and document changes. Rhino tools can run without a separate approval prompt, including in Plan mode.

To disable access for all clients of this Rhino instance, click **X** beside **rhDock · Instance connected** in the Agent tab. Choose **rhDockConnect** from the slash menu to reconnect. Restarting Rhino enables access again.

The agent can also edit files and run commands under your account. Check its permission settings and the [security guidance](https://github.com/Daxler-design/RhinoDock/blob/main/SECURITY.md).

## Use an external agent

At startup, rhDock adds a missing `rhdock` MCP entry for installed Claude Code, Codex, OpenCode and Pi clients. Set `RHDOCK_NO_AUTO_INSTALL=1` before starting Rhino to skip automatic registration. This leaves existing entries and Rhino access in place.

1. Start Rhino once after installation. Restart your agent so it can discover the server.
2. Ask it to "Read rhdock_guide and report the current Rhino document and Script without making changes." If several instances are open, use `rhdock_instances` to choose the right one. A tool that needs Rhino can start it.
3. Check the active document before making changes. If a write times out, inspect the result before retrying. Repeating the call can apply it twice.

If the server is missing, run the launcher for your client, then restart the client. For example, to register Codex on Windows:

```powershell
& "$env:LOCALAPPDATA\rhDock\host-tools\bin\rhdock.cmd" install codex
```

On macOS, run `"$HOME/Library/Application Support/rhDock/host-tools/bin/rhdock" install codex`. Substitute `claude`, `opencode` or `pi` as needed. Other clients can run the launcher with `mcp` over stdio. See [standalone agent instructions](RHDOCK.md) for the CLI.

## Images and history

Images from tools, supported local file links, and attachments appear in the conversation. Click a thumbnail to enlarge it, then zoom, pan, or save. A thumbnail can have lower resolution than its source; what the agent actually receives depends on the tool and harness.

The panel initially publishes the latest 100 history items and loads older pages when you scroll upward or choose Load earlier messages. Nearby message bodies are mounted while offscreen bodies use measured placeholders. Replayed history remains in host memory; this does not change the model's context or the harness's stored conversation. Search covers the currently loaded history.

The file-review tray labels the current Git worktree and branch. Its changes remain conversation checkpoints rather than the full `git status`; use Git for repository history.
