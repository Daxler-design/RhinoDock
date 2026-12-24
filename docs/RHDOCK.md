# Rhino access through rhDock

Agents reach Rhino through the `rhdock` MCP server, which Rhino registers with installed agents at startup. Its `rhdock_guide` tool returns the agent guide: connecting, the work loop, the Script contract and Preview conventions. The guide's source is [src/rhDock.Cli/Guide.md](https://github.com/Daxler-design/RhinoDock/blob/main/src/rhDock.Cli/Guide.md).

Check the active document with `get_context` and the repository with `rhdock_state` before editing. If a write times out, inspect state before retrying to avoid duplicate changes.

An agent without MCP support can use the same tools from PowerShell:

```powershell
$rhdock = "$env:LOCALAPPDATA\rhDock\host-tools\bin\rhdock.cmd"
& $rhdock guide
& $rhdock tools
& $rhdock call rhdock_state
& $rhdock call rhdock_set_input --args-file args.json
```

Without `--pid`, the CLI uses `RHDOCK_PID` or the most recently started Rhino; `& $rhdock instances` lists them.
