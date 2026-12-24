using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace rhDock.Cli;

/// <summary>
/// The rhDock MCP server: newline-delimited JSON-RPC on standard input and output. It forwards each tool call and resource read
/// to the running Rhino and returns Rhino's MCP-shaped result unchanged, images included. The catalog comes from Rhino, or from
/// the copy Rhino last wrote when none is running yet; a call then starts Rhino.
/// </summary>
internal static class McpServer
{
    private const string Instructions = """
        Rhino 8 with rhDock. rhDock runs one active C# Script from the Loaded Repository (a folder of Scripts); the Script's Ports are
        its inputs and outputs in the rhDock panel. Work loop: rhdock_state to see the active Script, its Ports, values, status and
        diagnostics; edit the Script file; rhdock_reload; rhdock_run; read diagnostics and rhdock_outputs; look with get_viewport_image.
        If rhdock_state shows no repository, open one with rhdock_open_repository and pick a Script with rhdock_select_script.
        Call rhdock_guide before writing or changing a Script: it has the Script contract, Port types, Preview conventions such as
        Item Colors, and Solver rules. Check RhinoCommon signatures with rhdock_rhino_type before writing code against an API you are unsure of. Rhino tools
        (get_context, run_command, run_python, run_csharp, ...) act on the active Rhino document. Use rhdock_bake to add results to the
        document. rhdock_instances lists running Rhinos and switches between them.
        """;

    private static readonly string[] Versions = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private static readonly SemaphoreSlim output = new(1, 1);
    private static Instance? bound;
    private static readonly SemaphoreSlim launching = new(1, 1);

    public static async Task<int> Run()
    {
        var stdout = Console.OpenStandardOutput();
        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var pending = new List<Task>();
        while (await stdin.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? message;
            try { message = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException) { await Write(stdout, Error(null, -32700, "Parse error")); continue; }
            if (message is null) continue;
            // Each request runs on its own, so a long Run does not hold up a ping or a list.
            pending.Add(Task.Run(async () =>
            {
                var reply = await Handle(message);
                if (reply is not null) await Write(stdout, reply);
            }));
            pending.RemoveAll(t => t.IsCompleted);
        }
        await Task.WhenAll(pending);
        return 0;
    }

    private static async Task Write(Stream stdout, JsonObject reply)
    {
        var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n");
        await output.WaitAsync();
        try { await stdout.WriteAsync(bytes); await stdout.FlushAsync(); }
        finally { output.Release(); }
    }

    private static JsonObject Result(JsonNode? id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
    private static JsonObject Text(string text, bool error = false) =>
        new() { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["isError"] = error };

    internal static async Task<JsonObject?> Handle(JsonObject message)
    {
        var id = message["id"];
        var method = message["method"]?.GetValue<string>() ?? "";
        var parameters = message["params"] as JsonObject;
        if (id is null) return null; // notifications: initialized, cancelled
        try
        {
            switch (method)
            {
                case "initialize":
                    var asked = parameters?["protocolVersion"]?.GetValue<string>();
                    return Result(id, new JsonObject
                    {
                        ["protocolVersion"] = Versions.Contains(asked) ? asked : Versions[0],
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject(), ["resources"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "rhdock", ["title"] = "rhDock for Rhino", ["version"] = typeof(McpServer).Assembly.GetName().Version?.ToString() },
                        ["instructions"] = Instructions,
                    });
                case "ping": return Result(id, new JsonObject());
                case "tools/list":
                    var tools = (await Catalog())?["tools"]?.DeepClone() as JsonArray ?? [];
                    tools.Insert(0, GuideTool());
                    tools.Add(InstancesTool());
                    return Result(id, new JsonObject { ["tools"] = tools });
                case "tools/call":
                    return Result(id, await Call(parameters?["name"]?.GetValue<string>() ?? "", parameters?["arguments"] as JsonObject ?? []));
                case "resources/list":
                    var resources = (await Catalog())?["resources"]?.DeepClone() as JsonArray ?? [];
                    resources.Insert(0, new JsonObject { ["uri"] = GuideUri, ["name"] = "rhdock-guide", ["title"] = "rhDock guide for agents",
                        ["description"] = "How rhDock runs Scripts: connecting, the work loop, the Script contract, Port types, Preview, Bake and Solvers.", ["mimeType"] = "text/markdown" });
                    return Result(id, new JsonObject { ["resources"] = resources });
                case "resources/templates/list":
                    return Result(id, new JsonObject { ["resourceTemplates"] = (await Catalog())?["resourceTemplates"]?.DeepClone() ?? new JsonArray() });
                case "resources/read":
                    var uri = parameters?["uri"]?.GetValue<string>() ?? "";
                    if (uri == GuideUri)
                        return Result(id, new JsonObject { ["contents"] = new JsonArray(new JsonObject { ["uri"] = GuideUri, ["mimeType"] = "text/markdown", ["text"] = Guide }) });
                    var (instance, why) = await Connect();
                    if (instance is null) return Error(id, -32002, why!);
                    return Result(id, await instance.Post(new JsonObject { ["method"] = "resource", ["name"] = uri }, TimeSpan.FromMinutes(2)));
                case "prompts/list": return Result(id, new JsonObject { ["prompts"] = new JsonArray() });
                default: return Error(id, -32601, "Method not found: " + method);
            }
        }
        catch (Exception ex) when (Instances.Unreachable(ex)) { return Error(id, -32603, ex.Message); }
    }

    /// <summary>The live catalog when Rhino runs, else the copy it last wrote; null before rhDock ever ran.</summary>
    private static async Task<JsonNode?> Catalog()
    {
        if (Current() is { } instance)
            try { return await instance.Post(new JsonObject { ["method"] = "catalog" }, TimeSpan.FromSeconds(30)); }
            catch (Exception ex) when (Instances.Unreachable(ex)) { }
        try { return JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(Instances.Folder, "catalog.json"))); }
        catch (Exception ex) when (Instances.Unreachable(ex) || ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>The bound instance while its Rhino runs; otherwise RHDOCK_PID or the newest one.</summary>
    private static Instance? Current()
    {
        if (bound is { } b && Instances.ByPid(b.Pid) is { } still) return bound = still;
        return bound = Instances.Default();
    }

    /// <summary>The instance to call, starting Rhino when none runs.</summary>
    private static async Task<(Instance?, string?)> Connect()
    {
        if (Current() is { } instance) return (instance, null);
        await launching.WaitAsync();
        try
        {
            if (Current() is { } started) return (started, null);
            var (launched, error) = await Instances.Launch(TimeSpan.FromMinutes(3), CancellationToken.None);
            bound = launched;
            return (launched, error);
        }
        finally { launching.Release(); }
    }

    private static async Task<JsonNode> Call(string name, JsonObject arguments)
    {
        if (name == "rhdock_instances") return await InstancesCall(arguments);
        if (name == "rhdock_guide") return Text(Guide);
        var (instance, why) = await Connect();
        if (instance is null) return Text(why!, error: true);
        try
        {
            return await instance.Post(new JsonObject
            {
                ["method"] = "call", ["name"] = name, ["arguments"] = arguments.DeepClone(), ["source"] = Environment.GetEnvironmentVariable("RHDOCK_SOURCE"),
            }, TimeSpan.FromMinutes(30));
        }
        catch (HostError ex) { return Text(ex.Message, error: true); }
    }

    internal const string GuideUri = "rhdock://guide";

    /// <summary>The agent guide shipped with this CLI; it needs no running Rhino.</summary>
    internal static string Guide { get; } = ReadGuide();

    private static string ReadGuide()
    {
        using var stream = typeof(McpServer).Assembly.GetManifestResourceStream("rhDock.Cli.Guide.md")
            ?? throw new InvalidOperationException("The rhDock guide is missing from the CLI.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static JsonObject GuideTool() => new()
    {
        ["name"] = "rhdock_guide",
        ["title"] = "rhDock Guide",
        ["description"] = "How rhDock works for agents: connecting to Rhino and a repository, the work loop, the Script contract (Ports, types, C# version), Preview conventions such as Item Colors, Bake, and Solver Scripts. Read it before writing or changing a Script.",
        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["openWorldHint"] = false },
    };

    private static JsonObject InstancesTool() => new()
    {
        ["name"] = "rhdock_instances",
        ["title"] = "Rhino Instances",
        ["description"] = "Lists running Rhino instances with rhDock and which one the tools act on. Pass pid to switch to another instance, or launch: true to start a new Rhino.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["pid"] = new JsonObject { ["type"] = "integer", ["description"] = "Rhino process id to use from now on." },
                ["launch"] = new JsonObject { ["type"] = "boolean", ["description"] = "Start a new Rhino and use it." },
            },
        },
        ["annotations"] = new JsonObject { ["readOnlyHint"] = false, ["destructiveHint"] = false },
    };

    private static async Task<JsonNode> InstancesCall(JsonObject arguments)
    {
        if (arguments["launch"]?.GetValue<bool>() == true)
        {
            var (launched, error) = await Instances.Launch(TimeSpan.FromMinutes(3), CancellationToken.None);
            if (launched is null) return Text(error!, error: true);
            bound = launched;
        }
        else if (arguments["pid"] is { } pidNode)
        {
            var pid = pidNode.GetValue<int>();
            bound = Instances.ByPid(pid);
            if (bound is null) return Text($"No rhDock in Rhino PID {pid}.", error: true);
        }
        var current = Current();
        var list = new JsonArray();
        foreach (var instance in Instances.Live())
            try
            {
                var status = await instance.Post(new JsonObject { ["method"] = "status" }, TimeSpan.FromSeconds(2));
                status["current"] = instance.Pid == current?.Pid;
                list.Add(status);
            }
            catch (Exception ex) when (Instances.Unreachable(ex)) { }
        return Text(new JsonObject { ["instances"] = list }.ToJsonString());
    }
}
