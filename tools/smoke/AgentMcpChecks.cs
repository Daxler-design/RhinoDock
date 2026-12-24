using System.Text;
using rhDock.Agents;

/// <summary>
/// Live: starts one agent through the adapter the Agent tab uses, with the rhDock MCP server registered as Rhino registers it,
/// and asks it to read rhdock_state from a running Rhino. Passes when the agent calls the tool, answers with that Rhino's PID,
/// and is never asked for permission to use rhDock's tools.
/// </summary>
static class AgentMcpChecks
{
    public static async Task Run(string id, string cli, int pid, string? model)
    {
        var harness = Harnesses.Get(id);
        if (harness.Id != id) throw new Exception($"Unknown agent {id}; known: {string.Join(", ", Harnesses.All.Select(h => h.Id))}.");
        var exe = Harnesses.Find(harness, null, AgentProcess.ExtendedPath());
        if (exe is null) { Console.WriteLine($"SKIP {id}: not installed."); return; }
        var dotnet = Environment.ProcessPath is { } host && Path.GetFileNameWithoutExtension(host) == "dotnet" ? host : "dotnet";
        AgentProcess.HostMcp = new HostMcpServer(dotnet, [Path.GetFullPath(cli), "mcp"], new Dictionary<string, string> { ["RHDOCK_PID"] = pid.ToString() });
        var cwd = Path.Combine(Path.GetTempPath(), $"rhdock-mcp-{id}-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cwd);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", "init -q") { WorkingDirectory = cwd })?.WaitForExit();
        var log = Path.Combine(cwd, "agent.log");
        var text = new StringBuilder();
        var tools = new List<string>();
        var permissions = new List<string>();
        using var agent = harness.Create(exe, line => { lock (log) File.AppendAllText(log, line + "\n"); });
        agent.Event += e =>
        {
            switch (e)
            {
                case TextDelta t: lock (text) text.Append(t.Text); break;
                case ToolCall { Title: { } title }: lock (tools) tools.Add(title); break;
                case PermissionAsked p:
                    lock (permissions) permissions.Add(p.Title);
                    _ = agent.ReplyPermissionAsync(p.SessionId, p.RequestId, "AllowOnce");
                    break;
            }
        };
        try
        {
            await agent.StartAsync(cwd);
            if (model is not null) await agent.SetOptionAsync(cwd, null, "model", model);
            var session = await agent.CreateAsync(cwd);
            var result = await agent.PromptAsync(cwd, session, new AgentPrompt(
                "Call the rhdock_state tool of the rhdock MCP server (no shell commands). Reply with only the value of its pid field.", [], [], [], Mode: "ask"))
                .WaitAsync(TimeSpan.FromMinutes(5));
            var answer = text.ToString();
            Console.WriteLine($"{id}: stop={result.Stop} error={result.Error} tools=[{string.Join(", ", tools.Distinct())}] permissions=[{string.Join(", ", permissions)}] answer={answer.Trim()}");
            if (result.Stop != "end_turn") throw new Exception($"{id}: the turn did not end normally.");
            if (!tools.Any(t => t.Contains("rhdock_state", StringComparison.OrdinalIgnoreCase))) throw new Exception($"{id}: rhdock_state was not called through MCP.");
            if (!answer.Contains(pid.ToString())) throw new Exception($"{id}: the answer lacks Rhino's PID {pid}.");
            // The Agent tab allows these without a card; the title must be recognized for that.
            foreach (var asked in permissions.Where(p => p.Contains("rhdock", StringComparison.OrdinalIgnoreCase)))
                if (!HostMcpServer.Owns(asked)) throw new Exception($"{id}: the panel would show a card for rhDock's tool: {asked}");
            Console.WriteLine($"PASS: {id} reaches Rhino through the injected MCP server.");
        }
        finally
        {
            try { Directory.Delete(cwd, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
