using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Rhino;
using rhDock.Agents;
using rhDock.RhinoAI;
using rhDock.RhinoAI.Server;
using rhDock.RhinoAI.Tools;

namespace rhDock.Rhino;

internal static class HostTools
{
    // One tool call at a time. Waiting is bounded and reports what holds Rhino, so a command left waiting for input never blocks
    // later calls silently.
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1), InputGrace = TimeSpan.FromSeconds(5), BusyTimeout = TimeSpan.FromSeconds(60);
    private static readonly ExecutionGate execution = new(Poll);
    private static readonly string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhDock", "host-tools");
    private static string? setupError;

    internal static void Initialize()
    {
        AgentHost.CreateHostConnection = Connect;
        try
        {
            var cli = Path.Combine(Path.GetDirectoryName(typeof(HostTools).Assembly.Location)!, "cli", "rhdock.dll");
            if (!File.Exists(cli)) throw new FileNotFoundException("The rhDock CLI payload is missing. Reinstall the complete package.");
            var runtime = FindRuntime();
            var bin = Path.Combine(directory, "bin", Environment.ProcessId.ToString());
            Directory.CreateDirectory(bin);
            var launcher = Path.Combine(bin, OperatingSystem.IsWindows() ? "rhdock.cmd" : "rhdock");
            if (OperatingSystem.IsWindows())
                File.WriteAllText(launcher, $"@echo off\r\n\"{runtime}\" \"{cli}\" %*\r\n");
            else
            {
                static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
                File.WriteAllText(launcher, $"#!/bin/sh\nexec {Quote(runtime)} {Quote(cli)} \"$@\"\n");
                File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            File.Copy(launcher, Path.Combine(directory, "bin", Path.GetFileName(launcher)), overwrite: true);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(directory, "bin", Path.GetFileName(launcher)),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            AgentProcess.HostToolsPath = bin;
            RegisterWithAgents(runtime, cli);
            // Harnesses started from the panel get the MCP server directly, bound to this Rhino; no prompt text is needed.
            AgentProcess.HostMcp = new HostMcpServer(runtime, [cli, "mcp"], new Dictionary<string, string> { ["RHDOCK_PID"] = Environment.ProcessId.ToString() });
        }
        catch (Exception ex) { setupError = ex.Message; HostLog.Write("host tools setup: " + ex.Message); }
    }

    /// <summary>
    /// Adds the rhdock MCP server to Claude Code, Codex, OpenCode and Pi when they are installed and lack it, in the background, so
    /// installing rhDock is all a user does. RHDOCK_NO_AUTO_INSTALL=1 turns this off.
    /// </summary>
    private static void RegisterWithAgents(string runtime, string cli)
    {
        if (Environment.GetEnvironmentVariable("RHDOCK_NO_AUTO_INSTALL") == "1") return;
        _ = Task.Run(() =>
        {
            try
            {
                var info = new System.Diagnostics.ProcessStartInfo(runtime) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                info.ArgumentList.Add(cli); info.ArgumentList.Add("install"); info.ArgumentList.Add("--missing");
                info.Environment["PATH"] = AgentProcess.ExtendedPath();
                using var process = System.Diagnostics.Process.Start(info)!;
                var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                process.WaitForExit();
                if (output.Trim().Length > 0) HostLog.Write("agent registration: " + output.Trim().Replace(Environment.NewLine, "; "));
            }
            catch (Exception ex) { HostLog.Write("agent registration: " + ex.Message); }
        });
    }

    private static string FindRuntime()
    {
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        for (var folder = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, executable))) return Path.Combine(folder.FullName, executable);
        return AgentProcess.Find("dotnet", null, AgentProcess.ExtendedPath()) ?? throw new FileNotFoundException("A .NET runtime is required to start the rhDock CLI.");
    }

    private static HostConnection Connect()
    {
        if (setupError is not null) throw new InvalidOperationException(setupError);
        return new HostConnection(Path.Combine(directory, "connections"), async (request, ct) =>
        {
            if (request.Method == "status")
                return await OnUi(() => Serialize(new
                {
                    pid = Environment.ProcessId, document = RhinoDoc.ActiveDoc?.RuntimeSerialNumber, path = RhinoDoc.ActiveDoc?.Path,
                    repository = SingleScriptHost.Current.Session.Repository
                }), ct);
            if (request.Method == "catalog") return await OnUi(Catalog, ct);
            var (doc, host) = await Responsive(OnUi(() => (RhinoDoc.ActiveDoc ?? throw new InvalidOperationException("Open a Rhino document first."),
                SingleScriptHost.Current), ct), ct);
            void Check()
            {
                ct.ThrowIfCancellationRequested();
                if (request.Name?.StartsWith("rhdock_", StringComparison.Ordinal) == true && host.BoundDocument != doc)
                    throw new InvalidOperationException("Activate the rhDock Script document before using Script tools.");
            }
            var services = new DocumentServices(doc);
            var registry = ToolRegistry.Scan(typeof(HostTools).Assembly, services);
            var resources = ResourceRegistry.Scan(typeof(HostTools).Assembly, services);
            if (request.Method == "tools") return Serialize(new { tools = registry.All.Where(t => !t.InPanelOnly).Select(t => new { t.Name, t.Description, readOnly = t.ReadOnly }) });
            if (request.Method == "describe")
                return registry.TryGet(request.Name ?? "", out var described) && !described.InPanelOnly
                    ? Serialize(Descriptor(described)) : throw new ArgumentException("Unknown tool: " + request.Name);
            if (request.Method == "resources") return Serialize(new { resources = resources.All.Select(r => new { r.Name, r.UriTemplate, r.Description, r.MimeType }) });
            if (request.Method == "resource")
            {
                var resource = resources.Match(request.Name ?? "", out var variables) ?? throw new ArgumentException("Unknown resource URI.");
                return await OnUiAsync(async () => { Check(); return Serialize(await resource.InvokeAsync(request.Name!, variables, services, ct)); }, ct);
            }
            if (request.Method != "call") throw new ArgumentException("Unknown request method.");
            if (!registry.TryGet(request.Name ?? "", out var tool) || tool.InPanelOnly) throw new ArgumentException("Unknown tool: " + request.Name);
            if (request.Arguments.ValueKind != JsonValueKind.Object) throw new ArgumentException("Tool arguments must be a JSON object.");
            var detail = request.Arguments.GetRawText();
            var arguments = request.Arguments.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
            // Escape must reach the command that another call is waiting on, so it does not queue behind that call.
            if (tool.Name == CancelCommandTool.Name) return Serialize(await tool.InvokeAsync(arguments, services, ct, Check));
            var lease = await execution.EnterAsync(tool.Name, BusyTimeout, async token => execution.HeldFor >= InputGrace
                && await WaitingForInput(doc, token) is { } waiting
                    ? $"Rhino is waiting for input in {waiting}. Answer it in Rhino or call {CancelCommandTool.Name}, then try again." : null, ct);
            var work = Execute();
            // A pick request waits for the user on purpose.
            if (tool.Name == "rhdock_request_pick") return await work;
            // A command that waits for input keeps this call running; report it instead of holding the client until the user answers.
            while (await Task.WhenAny(work, Task.Delay(Poll, ct)) != work)
            {
                ct.ThrowIfCancellationRequested();
                if (execution.HeldFor < InputGrace || await WaitingForInput(doc, ct) is not { } waiting) continue;
                _ = work.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return Serialize(new CallToolResult
                {
                    IsError = true,
                    Content = [ContentBlock.CreateText($"{tool.Name} has not finished: Rhino is waiting for input in {waiting}. "
                        + $"The command keeps Rhino busy until it ends. Answer it in Rhino, or call {CancelCommandTool.Name} to send Escape.")]
                });
            }
            return await work;

            async Task<string> Execute()
            {
                using var held = lease;
                try
                {
                    AgentHost.RecordInstanceTool(request.Source, tool.Name, "InProgress", detail, request.Id!);
                    // Cocoa must process the document activation before a command such as Undo is dispatched.
                    if (tool.Name is "run_command" or "run_python" or "run_csharp" or "close_doc")
                        await OnUi(() => { Check(); RhinoApp.SetFocusToMainWindow(doc); return true; }, ct);
                    var result = await tool.InvokeAsync(arguments, services, ct, () =>
                    {
                        Check();
                        if (host.Running || host.ActivePick is not null) throw new InvalidOperationException("rhDock is busy running the Script or waiting for a pick. Wait until it finishes.");
                        if (CancelCommandTool.Describe() is { } running)
                            throw new InvalidOperationException($"Rhino is running {running}. Finish it in Rhino or call {CancelCommandTool.Name}, then try again.");
                        if (!tool.ReadOnly) DocumentSaveDiagnostics.Write("tool-begin:" + tool.Name + ":" + request.Id, doc);
                    });
                    var json = Serialize(result);
                    AgentHost.RecordInstanceTool(request.Source, tool.Name, result.IsError ? "Failed" : "Completed", detail, request.Id!, json);
                    await OnUi(() =>
                    {
                        if (!tool.ReadOnly) DocumentSaveDiagnostics.Write("tool-end:" + tool.Name + ":" + request.Id, doc);
                        host.Refresh(); return true;
                    }, ct);
                    return json;
                }
                catch (Exception ex) { AgentHost.RecordInstanceTool(request.Source, tool.Name, "Failed", ex.Message, request.Id!); throw; }
            }
        }, publishInstance: true);
    }

    /// <summary>
    /// The whole catalog in MCP shape: every external tool with its schema and annotations, and the resources. Also written to
    /// host-tools/catalog.json, so an MCP client can list the tools before Rhino starts.
    /// </summary>
    private static string Catalog()
    {
        var services = new DocumentServices(RhinoDoc.ActiveDoc!);
        var registry = ToolRegistry.Scan(typeof(HostTools).Assembly, services);
        var resources = ResourceRegistry.Scan(typeof(HostTools).Assembly, services);
        var json = Serialize(new
        {
            version = typeof(HostTools).Assembly.GetName().Version?.ToString(),
            tools = registry.All.Where(t => !t.InPanelOnly).OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => new ToolDescriptor
            {
                Name = t.Name, Title = t.Title, Description = t.Description, InputSchema = t.InputSchema,
                Annotations = new ToolAnnotations { Title = t.Title, ReadOnlyHint = t.ReadOnly, DestructiveHint = t.Destructive }
            }),
            resources = resources.All.Where(r => !r.IsTemplated).Select(r => new ResourceDescriptor { Uri = r.UriTemplate, Name = r.Name, Description = r.Description, MimeType = r.MimeType }),
            resourceTemplates = resources.All.Where(r => r.IsTemplated).Select(r => new ResourceTemplateDescriptor { UriTemplate = r.UriTemplate, Name = r.Name, Description = r.Description, MimeType = r.MimeType }),
        });
        try { File.WriteAllText(Path.Combine(directory, "catalog.json"), json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { HostLog.Write("catalog cache: " + ex.Message); }
        return json;
    }

    private static object Descriptor(ToolHandler tool) => new { tool.Name, tool.Title, tool.Description, tool.InputSchema, readOnly = tool.ReadOnly, destructive = tool.Destructive };
    internal static string Serialize(object value) => JsonSerializer.Serialize(value, McpSerializer.Options);

    /// <summary>The waiting command when Rhino sits in a command prompt; null when it does not, or when the UI thread is computing.</summary>
    private static async Task<string?> WaitingForInput(RhinoDoc doc, CancellationToken ct)
    {
        try { return await OnUi(() => CancelCommandTool.WaitingForInput(doc), ct).WaitAsync(Poll, ct); }
        catch (TimeoutException) { return null; }
    }

    /// <summary>Bounds a wait for the UI thread, which a long computation can occupy without pumping messages.</summary>
    private static async Task<T> Responsive<T>(Task<T> task, CancellationToken ct)
    {
        try { return await task.WaitAsync(BusyTimeout, ct); }
        catch (TimeoutException) { throw new InvalidOperationException(execution.Busy($"Rhino did not respond within {(int)BusyTimeout.TotalSeconds} s; its UI thread is occupied.")); }
    }

    private static Task<T> OnUi<T>(Func<T> action, CancellationToken ct) => OnUiAsync(() => Task.FromResult(action()), ct);
    private static Task<T> OnUiAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ct.Register(() => result.TrySetCanceled(ct));
        RhinoApp.InvokeOnUiThread((Action)(async () =>
        {
            try { ct.ThrowIfCancellationRequested(); result.TrySetResult(await action()); }
            catch (Exception ex) { result.TrySetException(ex); }
            finally { registration.Dispose(); }
        }));
        return result.Task;
    }
}
