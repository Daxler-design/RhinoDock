using System.Diagnostics;
using System.Text.Json.Nodes;
using rhDock.Agents;

/// <summary>
/// A stopped agent must not leave descendants behind: an ACP agent's tree (on Windows cmd, then the agent, then the MCP servers it
/// starts) once outlived the host and kept rhdock.dll locked. The fixture agent answers ACP initialize with its own process ID and its
/// child's, then either ignores stdin closing ("stubborn") or exits and leaves its child behind ("quits").
/// </summary>
static class AgentProcessTreeChecks
{
    public static async Task Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), "rhdock-tree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var watched = new List<Process>();
        try
        {
            // StopAll is the host shutdown path: the tree is gone when it returns, inside the grace period.
            var (acp, tree) = await Start(folder, "stubborn", watched);
            acp.Dispose();
            AgentProcess.StopAll();
            Expect(tree, TimeSpan.FromSeconds(2), "AgentProcess.StopAll must end a stopped agent's whole tree before it returns.");
            Console.WriteLine("PASS: host shutdown ends a stopped agent's tree at once, grandchild included.");

            // An agent that ignores stdin closing is killed with its tree once the grace period ends, without host shutdown.
            (acp, tree) = await Start(folder, "stubborn", watched);
            acp.Dispose();
            Expect(tree, AgentProcess.StopGrace + TimeSpan.FromSeconds(5), "A stopped agent that keeps running must lose its whole tree after the grace period.");
            Console.WriteLine("PASS: an agent that ignores stdin closing is killed with its tree after the grace period.");

            // An agent that exits on stdin closing must not leave an orphan whose parent is already gone.
            (acp, tree) = await Start(folder, "quits", watched);
            acp.Dispose();
            Expect(tree, AgentProcess.StopGrace + TimeSpan.FromSeconds(5), "An agent that exits must not leave its child running.");
            Console.WriteLine("PASS: an agent that exits on stdin closing leaves no orphaned descendant.");

            if (OperatingSystem.IsWindows())
            {
                // A host that ends without stopping its agent (a crash, a killed smoke run) still takes the agent tree with it.
                var host = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true }
                    .WithArguments(Self("--fake-agent-host", folder)))!;
                watched.Add(host);
                var line = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)) ?? throw new Exception("The fixture host did not start its agent.");
                tree = Watch(line, watched);
                host.Kill();
                Expect(tree, TimeSpan.FromSeconds(5), "An agent tree must end when its host process is killed without stopping it.");
                Console.WriteLine("PASS: killing the host without stopping its agent still ends the agent tree.");
            }
            else Console.WriteLine("SKIP: host-kill containment needs a Windows job object.");
        }
        finally
        {
            foreach (var process in watched)
            {
                try { if (!process.HasExited) process.Kill(); } catch (Exception) { }
                process.Dispose();
            }
            AgentProcess.StopAll();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    /// <summary>Runs inside a fixture host process: starts a stubborn agent, prints its process IDs, and waits to be killed.</summary>
    public static async Task Host(string folder)
    {
        var acp = new AcpAgent("Fixture", Shim(folder, "stubborn"), [], _ => { });
        Console.WriteLine((await acp.StartAsync(folder)).Version);
        await Console.In.ReadLineAsync();
    }

    /// <summary>The fixture ACP agent: answers initialize with "agent-id:child-id", then acts on stdin closing as its mode says.</summary>
    public static void Agent(string mode)
    {
        var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true }
            .WithArguments(Self("--sleeper")))!;
        while (Console.ReadLine() is { } line)
        {
            if (JsonNode.Parse(line) is not JsonObject { } request || request["method"]?.ToString() != "initialize") continue;
            Console.WriteLine(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = request["id"]?.DeepClone(),
                ["result"] = new JsonObject { ["protocolVersion"] = 1, ["agentCapabilities"] = new JsonObject(), ["agentInfo"] = new JsonObject { ["name"] = "fixture", ["version"] = $"{Environment.ProcessId}:{child.Id}" } },
            }.ToJsonString());
            Console.Out.Flush();
        }
        if (mode == "stubborn") Thread.Sleep(Timeout.Infinite);
    }

    private static async Task<(AcpAgent, Process[])> Start(string folder, string mode, List<Process> watched)
    {
        var acp = new AcpAgent("Fixture", Shim(folder, mode), [], _ => { });
        var info = await acp.StartAsync(folder).WaitAsync(TimeSpan.FromSeconds(60));
        return (acp, Watch(info.Version, watched));
    }

    // Opening each process now keeps its identity, so a reused process ID cannot pass for a survivor or a clean exit.
    private static Process[] Watch(string? ids, List<Process> watched)
    {
        var tree = (ids ?? "").Split(':').Select(id => Process.GetProcessById(int.Parse(id))).ToArray();
        foreach (var process in tree) _ = process.SafeHandle;
        watched.AddRange(tree);
        if (tree.Length != 2) throw new Exception("The fixture agent did not report its process IDs: " + ids);
        return tree;
    }

    private static void Expect(Process[] tree, TimeSpan within, string failure)
    {
        var deadline = DateTime.UtcNow + within;
        foreach (var process in tree)
            if (!process.WaitForExit((int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds))) throw new Exception(failure + $" Process {process.Id} survived.");
    }

    // On Windows the agent starts through an npm-style .cmd shim, as cursor-agent does, so the tree has cmd.exe at its root.
    private static string Shim(string folder, string mode)
    {
        var args = Self("--fake-acp-agent", mode);
        if (!OperatingSystem.IsWindows()) return WriteScript(Path.Combine(folder, "agent-" + mode), "#!/bin/sh\nexec " + string.Join(' ', new[] { Environment.ProcessPath! }.Concat(args).Select(a => "'" + a.Replace("'", "'\\''") + "'")) + "\n");
        return WriteScript(Path.Combine(folder, "agent-" + mode + ".cmd"), "@echo off\r\n" + string.Join(' ', new[] { Environment.ProcessPath! }.Concat(args).Select(a => "\"" + a + "\"")) + "\r\n");
    }

    private static string WriteScript(string path, string text)
    {
        File.WriteAllText(path, text);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static string[] Self(params string[] args) =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? [typeof(AgentProcessTreeChecks).Assembly.Location, .. args] : args;

    private static ProcessStartInfo WithArguments(this ProcessStartInfo info, IEnumerable<string> args)
    {
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }
}
