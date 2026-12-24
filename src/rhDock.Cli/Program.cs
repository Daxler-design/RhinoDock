using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using rhDock.Cli;

var indented = new JsonSerializerOptions { WriteIndented = true };
try
{
    if (args is ["--help"] or ["-h"] or [])
    {
        Console.WriteLine("""
            rhdock mcp                          MCP server on standard input/output (register it with your agent)
            rhdock install [claude|codex|opencode|pi|all]   register the MCP server with installed agents
            rhdock guide                        how rhDock works for agents: work loop, Script contract, Preview conventions
            rhdock instances                    running Rhino instances with rhDock
            rhdock [--pid PID] status | tools | describe NAME | resources | resource URI
            rhdock [--pid PID] call NAME [--args JSON | --args-file FILE, or - for standard input] [--source VIEW_ID]
            Without --pid, rhdock uses RHDOCK_PID or the most recently started Rhino.
            """);
        return 0;
    }
    if (args is ["mcp", ..]) return await McpServer.Run();
    if (args is ["guide"]) { Console.WriteLine(McpServer.Guide); return 0; }
    if (args is ["install", ..])
        return Installer.Run(args.Skip(1).FirstOrDefault(a => !a.StartsWith("--")) ?? "all", missing: args.Contains("--missing"));
    if (args is ["instances"])
    {
        var list = new JsonArray();
        foreach (var instance in Instances.Live())
            try { list.Add(await instance.Post(new JsonObject { ["method"] = "status" }, TimeSpan.FromSeconds(2))); }
            catch (Exception ex) when (Instances.Unreachable(ex)) { }
        Console.WriteLine(new JsonObject { ["instances"] = list }.ToJsonString(indented));
        return 0;
    }

    var at = 0;
    Instance? selected = null;
    if (args[0] == "--pid")
    {
        if (args.Length < 3 || !int.TryParse(args[1], out var pid)) throw new ArgumentException("Usage: rhdock --pid PID COMMAND");
        selected = Instances.ByPid(pid) ?? throw new InvalidOperationException($"No rhDock in Rhino PID {pid}. Run rhdock instances.");
        at = 2;
    }
    else if (args[0] == "--connection")
    {
        if (args.Length < 3) throw new ArgumentException("Usage: rhdock --connection FILE COMMAND");
        selected = Instances.FromFile(Path.GetFullPath(args[1]));
        at = 2;
    }
    selected ??= Instances.Default() ?? throw new InvalidOperationException("No Rhino with rhDock is running. Start Rhino 8 (rhDock loads with it), or let an MCP client start it.");
    var method = args[at++];
    if (method is not ("status" or "tools" or "describe" or "call" or "resources" or "resource")) throw new ArgumentException("Unknown command. Use --help.");
    string? name = null;
    if (method is "describe" or "call" or "resource")
    {
        if (args.Length <= at) throw new ArgumentException("This command requires a tool name or resource URI.");
        name = args[at++];
    }
    JsonNode arguments = new JsonObject();
    string? source = null;
    while (at < args.Length)
    {
        if (at + 1 >= args.Length) throw new ArgumentException("Unexpected argument: " + args[at]);
        var flag = args[at++]; var value = args[at++];
        switch (flag)
        {
            case "--source": source = value; break;
            case "--target" or "--request-id": break; // accepted from older instructions; no longer needed
            case "--args" or "--args-file":
                var supplied = flag == "--args" ? value : value == "-" ? await Console.In.ReadToEndAsync() : await File.ReadAllTextAsync(value);
                arguments = string.IsNullOrWhiteSpace(supplied) ? new JsonObject() : JsonNode.Parse(supplied) as JsonObject
                    ?? throw new ArgumentException("Tool arguments must be a JSON object.");
                break;
            default: throw new ArgumentException("Unknown flag: " + flag);
        }
    }
    var result = await selected.Post(new JsonObject { ["method"] = method, ["name"] = name, ["arguments"] = arguments, ["source"] = source ?? Environment.GetEnvironmentVariable("RHDOCK_SOURCE") }, TimeSpan.FromMinutes(10));
    // A shell cannot show pictures: write each image to a file and give its path instead of base64.
    if (result["content"] is JsonArray content)
        foreach (var item in content.OfType<JsonObject>())
            if (item["type"]?.GetValue<string>() == "image" && item["data"] is JsonValue data)
            {
                var extension = item["mimeType"]?.GetValue<string>() == "image/png" ? ".png" : ".jpg";
                var image = Path.Combine(Instances.Folder, "images", Guid.NewGuid().ToString("N") + extension);
                Directory.CreateDirectory(Path.GetDirectoryName(image)!);
                await File.WriteAllBytesAsync(image, Convert.FromBase64String(data.GetValue<string>()));
                item.Remove("data");
                item["path"] = image;
                item["markdown"] = $"![{(name?.Contains("viewport", StringComparison.OrdinalIgnoreCase) == true ? "Viewport" : "Image")}](<{image}>)";
            }
    Console.WriteLine(result.ToJsonString(indented));
    return result["isError"]?.GetValue<bool>() == true ? 1 : 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = ex.Message }));
    return 1;
}

namespace rhDock.Cli
{
    /// <summary>A running Rhino with rhDock, from the descriptor it publishes in host-tools/connections.</summary>
    internal sealed class Instance(JsonNode descriptor)
    {
        public int Pid { get; } = descriptor["pid"]?.GetValue<int>() ?? 0;
        public long Started { get; } = descriptor["started"]?.GetValue<long>() ?? 0;

        /// <summary>Sends one request; a host error comes back as an exception with its message.</summary>
        public async Task<JsonNode> Post(JsonObject payload, TimeSpan timeout, CancellationToken ct = default)
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = timeout };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", descriptor["token"]!.GetValue<string>());
            using var response = await client.PostAsync(descriptor["endpoint"]!.GetValue<string>(),
                new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            var node = text.Length == 0 ? null : JsonNode.Parse(text);
            if (!response.IsSuccessStatusCode)
                throw new HostError(node?["error"]?.GetValue<string>() ?? $"Rhino answered {(int)response.StatusCode}.");
            return node ?? throw new InvalidDataException("Rhino returned nothing.");
        }
    }

    internal sealed class HostError(string message) : Exception(message);

    internal static class Instances
    {
        public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhDock", "host-tools");
        private static string Connections => Path.Combine(Folder, "connections");

        public static bool Unreachable(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or ArgumentException or HttpRequestException or TaskCanceledException or InvalidDataException or HostError;

        public static Instance? FromFile(string path)
        {
            try { return JsonNode.Parse(File.ReadAllText(path)) is { } node ? new Instance(node) : null; }
            catch (Exception ex) when (Unreachable(ex)) { return null; }
        }

        /// <summary>Instances whose process is still running, newest first. A crashed Rhino's descriptor is skipped.</summary>
        public static List<Instance> Live()
        {
            var found = new List<Instance>();
            if (!Directory.Exists(Connections)) return found;
            foreach (var path in Directory.EnumerateFiles(Connections, "pid-*.json"))
                if (FromFile(path) is { Pid: > 0 } instance && Running(instance.Pid)) found.Add(instance);
            return [.. found.OrderByDescending(i => i.Started)];
        }

        private static bool Running(int pid)
        {
            try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        public static Instance? ByPid(int pid) => Live().FirstOrDefault(i => i.Pid == pid);

        /// <summary>RHDOCK_PID when that Rhino still runs, else the most recently started one.</summary>
        public static Instance? Default() =>
            (int.TryParse(Environment.GetEnvironmentVariable("RHDOCK_PID"), out var pid) ? ByPid(pid) : null) ?? Live().FirstOrDefault();

        /// <summary>Rhino 8's executable: RHDOCK_RHINO, else the standard install location.</summary>
        public static string? RhinoExecutable()
        {
            if (Environment.GetEnvironmentVariable("RHDOCK_RHINO") is { Length: > 0 } custom && (File.Exists(custom) || Directory.Exists(custom))) return custom;
            string[] candidates = OperatingSystem.IsWindows()
                ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Rhino 8", "System", "Rhino.exe")]
                : ["/Applications/Rhino 8.app", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", "Rhino 8.app")];
            return candidates.FirstOrDefault(c => File.Exists(c) || Directory.Exists(c));
        }

        /// <summary>Starts Rhino and waits until rhDock answers in it, or returns null with the reason.</summary>
        public static async Task<(Instance? Instance, string? Error)> Launch(TimeSpan wait, CancellationToken ct)
        {
            var rhino = RhinoExecutable();
            if (rhino is null) return (null, "Rhino 8 was not found. Set RHDOCK_RHINO to its executable, or start Rhino yourself.");
            var before = Live().Select(i => i.Pid).ToHashSet();
            if (OperatingSystem.IsMacOS()) Process.Start("open", ["-n", "-a", rhino]);
            else Process.Start(new ProcessStartInfo(rhino, "/nosplash") { UseShellExecute = false });
            var until = DateTime.UtcNow + wait;
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(1000, ct);
                foreach (var instance in Live().Where(i => !before.Contains(i.Pid)))
                    try { await instance.Post(new JsonObject { ["method"] = "status" }, TimeSpan.FromSeconds(2), ct); return (instance, null); }
                    catch (Exception ex) when (Unreachable(ex)) { }
            }
            return (null, $"Rhino started but rhDock did not answer within {wait.TotalSeconds:0} seconds. Check that rhDock is installed and loaded.");
        }
    }
}
