using System.ComponentModel;

using static rhDock.RhinoAI.Tools.ToolResult;
using rhDock.RhinoAI.Server;

using Rhino;

using global::Rhino.Commands;
using global::Rhino.Input;

namespace rhDock.RhinoAI.Tools;

[McpServerToolType]
internal static class CancelCommandTool
{
    // Host tool dispatch runs this tool outside the shared execution gate, so it reaches Rhino while another call waits on a command.
    internal const string Name = "cancel_command";

    [McpServerTool(Name, "Cancel Rhino Command", false, false)]
    [Description("Send Escape to the Rhino command that is running, for example one started by run_command that waits for input. Use it when a tool reports that Rhino is waiting for input in a command.")]
    public static IToolResult CancelCommand(RhinoDoc doc)
    {
        if (Describe() is not { } running) return Success(ContentBlock.CreateText("No Rhino command is running."));
        RhinoApp.PostCancelEvent(doc.RuntimeSerialNumber);
        return Success(ContentBlock.CreateText($"Sent Escape to {running}. Rhino tools are available again once the command has ended."));
    }

    /// <summary>The running command and its prompt, or null when no command runs. Call on the UI thread.</summary>
    internal static string? Describe()
    {
        if (!Command.InCommand()) return null;
        var names = (Command.GetCommandStack() ?? []).Select(id => Command.LookupCommandName(id, true)).Where(n => !string.IsNullOrEmpty(n)).ToArray();
        var prompt = RhinoApp.CommandPrompt?.Trim();
        return (names.Length == 0 ? "a Rhino command" : $"command '{string.Join(" > ", names)}'")
            + (string.IsNullOrEmpty(prompt) ? "" : $" (prompt: \"{prompt}\")");
    }

    /// <summary>The waiting command when Rhino is in a command that waits for input, otherwise null. Call on the UI thread.</summary>
    internal static string? WaitingForInput(RhinoDoc doc) => RhinoGet.InGet(doc) ? Describe() : null;
}
