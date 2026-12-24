using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace rhDock.Cli;

/// <summary>
/// Registers the MCP server with the agents installed for this user, through each agent's own command where it has one. The
/// registration runs the stable launcher Rhino rewrites at every start, so it keeps working across rhDock updates.
/// </summary>
internal static class Installer
{
    private static string Launcher => Path.Combine(Instances.Folder, "bin", OperatingSystem.IsWindows() ? "rhdock.cmd" : "rhdock");

    /// <summary>The command and arguments an agent runs. A .cmd needs cmd.exe: Node and Rust will not start one directly.</summary>
    internal static (string Command, string[] Args) Server() => OperatingSystem.IsWindows()
        ? ("cmd", ["/c", Launcher, "mcp"]) : (Launcher, ["mcp"]);

    /// <param name="missing">Only agents that lack an rhdock entry: what Rhino runs at every start, so a new agent install is picked up.</param>
    public static int Run(string which, bool missing = false)
    {
        if (!File.Exists(Launcher))
        {
            Console.Error.WriteLine($"The rhdock launcher is missing ({Launcher}). Start Rhino 8 with rhDock installed once, then run this again.");
            return 1;
        }
        var (command, args) = Server();
        var done = 0;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool Has(string file, string text) { try { return File.Exists(file) && File.ReadAllText(file).Contains(text, StringComparison.Ordinal); } catch (IOException) { return false; } }
        if (which is "all" or "claude" && !(missing && Exec("claude", ["mcp", "get", "rhdock"]) is not null))
            done += Agent("claude", ["mcp", "remove", "--scope", "user", "rhdock"], ["mcp", "add", "--scope", "user", "rhdock", "--", command, .. args], which == "claude");
        if (which is "all" or "codex" && !(missing && Has(Path.Combine(home, ".codex", "config.toml"), "[mcp_servers.rhdock]")))
            done += Agent("codex", ["mcp", "remove", "rhdock"], ["mcp", "add", "rhdock", "--", command, .. args], which == "codex");
        if (which is "all" or "opencode" && !(missing && Has(OpenCodeConfig(), "\"rhdock\"")))
            done += OpenCode(command, args, which == "opencode");
        if (which is "all" or "pi" && !(missing && Has(Path.Combine(home, ".pi", "agent", "mcp.json"), "\"rhdock\"")))
            done += Agent("pi", ["mcp", "remove", "rhdock"], ["mcp", "add", "rhdock", "--", command, .. args], which == "pi");
        if (missing) return 0;
        if (which is not ("all" or "claude" or "codex" or "opencode" or "pi"))
        {
            Console.Error.WriteLine("Unknown agent. Use claude, codex, opencode, pi, or all. For any other MCP client, add this stdio server:");
            which = "";
        }
        if (done == 0)
            Console.WriteLine("No agent was registered. Add this stdio server to your MCP client:\n" + new JsonObject
            {
                ["rhdock"] = new JsonObject { ["command"] = command, ["args"] = new JsonArray(args.Select(a => (JsonNode?)a).ToArray()) }
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return which.Length == 0 ? 1 : 0;
    }

    private static int Agent(string executable, string[] remove, string[] add, bool asked)
    {
        if (Exec(executable, ["--version"]) is null)
        {
            if (asked) Console.Error.WriteLine($"{executable} was not found on PATH.");
            return 0;
        }
        Exec(executable, remove); // an earlier registration may point elsewhere
        if (Exec(executable, add) is null) { Console.Error.WriteLine($"{executable} did not accept the MCP server."); return 0; }
        Console.WriteLine($"Registered rhdock with {executable}.");
        return 1;
    }

    /// <summary>Runs a command (through cmd on Windows, for npm shims) and returns its output, or null when it fails.</summary>
    private static string? Exec(string executable, string[] args)
    {
        var info = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd") { ArgumentList = { "/c", executable } } : new ProcessStartInfo(executable);
        foreach (var a in args) info.ArgumentList.Add(a);
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.UseShellExecute = false;
        try
        {
            using var process = Process.Start(info)!;
            var text = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60_000)) { process.Kill(true); return null; }
            return process.ExitCode == 0 ? text.Result : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static string OpenCodeConfig()
    {
        var folder = Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "opencode");
        return new[] { "opencode.jsonc", "opencode.json" }.Select(f => Path.Combine(folder, f)).FirstOrDefault(File.Exists) ?? Path.Combine(folder, "opencode.json");
    }

    /// <summary>OpenCode has no non-interactive add, so its global config file gets the entry; other settings stay as they are.</summary>
    private static int OpenCode(string command, string[] args, bool asked)
    {
        if (Exec("opencode", ["--version"]) is null)
        {
            if (asked) Console.Error.WriteLine("opencode was not found on PATH.");
            return 0;
        }
        var path = OpenCodeConfig();
        var folder = Path.GetDirectoryName(path)!;
        JsonObject config;
        try
        {
            config = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? []
                : new JsonObject { ["$schema"] = "https://opencode.ai/config.json" };
        }
        catch (JsonException ex) { Console.Error.WriteLine($"Could not read {path}: {ex.Message}"); return 0; }
        if (config["mcp"] is not JsonObject mcp) config["mcp"] = mcp = [];
        mcp["rhdock"] = new JsonObject
        {
            ["type"] = "local", ["enabled"] = true,
            ["command"] = new JsonArray(new[] { command }.Concat(args).Select(a => (JsonNode?)a).ToArray()),
        };
        Directory.CreateDirectory(folder);
        File.WriteAllText(path, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Registered rhdock with opencode ({path}).");
        return 1;
    }
}
