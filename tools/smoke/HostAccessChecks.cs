using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using rhDock.Agents;
using rhDock.Core;
using rhDock.Rhino;
using rhDock.RhinoAI.Server;
using rhDock.RhinoAI.Tools;

internal static class HostAccessChecks
{
    public static async Task Run(string cli)
    {
        static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
        var folder = Path.Combine(Path.GetTempPath(), "rhdock-host-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var registry = ToolRegistry.Scan(typeof(HostAccessChecks).Assembly, new Services());
            Check(registry.TryGet("fixture_json", out var jsonTool), "Fixture tool was not discovered.");
            Check(!jsonTool.InputSchema.GetProperty("properties").GetProperty("value").TryGetProperty("type", out _), "Raw JSON input was incorrectly constrained to an object.");
            var nullResult = await jsonTool.InvokeAsync(new Dictionary<string, JsonElement> { ["value"] = JsonSerializer.Deserialize<JsonElement>("null") }, new Services(), default);
            Check(!nullResult.IsError && nullResult.Content.Any(c => c.Text == "Null"), "The real dispatcher rejected JSON null used to clear an input.");
            var missing = await jsonTool.InvokeAsync(new Dictionary<string, JsonElement>(), new Services(), default);
            Check(missing.IsError, "The dispatcher accepted a missing required input.");
            var validated = false;
            await jsonTool.InvokeAsync(new Dictionary<string, JsonElement> { ["value"] = JsonSerializer.Deserialize<JsonElement>("7") }, new Services(), default, () => validated = true);
            Check(validated, "The dispatcher skipped target validation on the UI thread.");
            Check(registry.TryGet("fixture_layout", out var layoutTool), "Layout fixture was not discovered.");
            var layoutResult = await layoutTool.InvokeAsync(new Dictionary<string, JsonElement>
            {
                ["section"] = JsonSerializer.Deserialize<JsonElement>("{\"groups\":[{\"name\":\"Settings\",\"ports\":[\"values\",\"factor\"],\"previewOff\":true}],\"ungrouped\":[\"enabled\"]}")
            }, new Services(), default);
            Check(!layoutResult.IsError, "Typed layout JSON failed to bind.");
            var boundLayout = JsonSerializer.Deserialize<SectionLayout>(layoutResult.Content.Single().Text!, McpSerializer.Options)!;
            Check(boundLayout.Groups[0].PreviewOff == true && boundLayout.Groups[0].Ports.SequenceEqual(new[] { "values", "factor" })
                && boundLayout.Ungrouped.SequenceEqual(new[] { "enabled" }), "Layout binding lost group Preview or Port order.");
            Console.WriteLine("PASS: actual tool discovery, JSON schema/null binding, required inputs, and execution-time target validation.");
            var gate = new ExecutionGate(TimeSpan.FromMilliseconds(50));
            var held = await gate.EnterAsync("run_command", TimeSpan.FromSeconds(5), _ => Task.FromResult<string?>(null), default);
            Check(gate.Holder == "run_command", "The execution gate lost its holder.");
            var clock = Stopwatch.StartNew();
            try { await gate.EnterAsync("get_context", TimeSpan.FromMilliseconds(300), _ => Task.FromResult<string?>(null), default); throw new Exception("A held gate admitted a second call."); }
            catch (InvalidOperationException ex) { Check(ex.Message.StartsWith("Rhino is busy: run_command has been running for", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(3), "The bounded wait did not report the busy holder: " + ex.Message); }
            clock.Restart();
            try
            {
                await gate.EnterAsync("get_context", TimeSpan.FromMinutes(5), _ => Task.FromResult<string?>("Rhino is waiting for input in command 'RhinoDockMirror'. Answer it in Rhino or call cancel_command, then try again."), default);
                throw new Exception("A gate held by a waiting command admitted a second call.");
            }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("waiting for input in command 'RhinoDockMirror'", StringComparison.Ordinal) && ex.Message.Contains("cancel_command", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(3), "A command waiting for input did not end the wait with its name: " + ex.Message); }
            held.Dispose(); held.Dispose();
            Check(gate.Holder is null, "Releasing the gate kept its holder.");
            using (await gate.EnterAsync("rhdock_state", TimeSpan.FromSeconds(1), _ => Task.FromResult<string?>(null), default))
            {
                try { await gate.EnterAsync("rhdock_run", TimeSpan.FromMilliseconds(150), _ => Task.FromResult<string?>(null), default); throw new Exception("A repeated release admitted two calls."); }
                catch (InvalidOperationException ex) { Check(ex.Message.Contains("rhdock_state", StringComparison.Ordinal), "The busy message named the wrong holder: " + ex.Message); }
            }
            Console.WriteLine("PASS: the execution gate bounds waits, names the busy tool or the command waiting for input, and releases once.");
            var executions = 0;
            using var connection = new HostConnection(folder, async (request, ct) =>
            {
                if (request.Method == "status") return "{\"pid\":1}";
                if (request.Method == "call") Interlocked.Increment(ref executions);
                await Task.Delay(25, ct);
                if (request.Name == "fails") throw new InvalidOperationException("Fixture failure");
                if (request.Name == "image") return "{\"content\":[{\"type\":\"image\",\"mimeType\":\"image/png\",\"data\":\"iVBORw0KGgo=\"},{\"type\":\"text\",\"text\":\"camera metadata\"}]}";
                return "{\"content\":[{\"type\":\"text\",\"text\":\"done\"}]}";
            });
            using var credentials = JsonDocument.Parse(File.ReadAllText(connection.FilePath));
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(connection.Endpoint) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials.RootElement.GetProperty("token").GetString());
            Task<HttpResponseMessage> Post(HostRequest request) => client.PostAsync("", new StringContent(JsonSerializer.Serialize(request, HostConnection.Json), Encoding.UTF8, "application/json"));
            using (var denied = await new HttpClient(new HttpClientHandler { UseProxy = false }).PostAsync(connection.Endpoint, new StringContent("{}"))) Check(denied.StatusCode == HttpStatusCode.Forbidden, "Missing authorization was accepted.");
            client.DefaultRequestHeaders.Add("Origin", "http://localhost");
            using (var denied = await Post(new("tools", Arguments: JsonSerializer.SerializeToElement(new { })))) Check(denied.StatusCode == HttpStatusCode.Forbidden, "Browser-origin request was accepted.");
            client.DefaultRequestHeaders.Remove("Origin");
            var arguments = JsonSerializer.SerializeToElement(new { value = 3 });
            using (var ok = await Post(new("call", "mutate", arguments))) Check(ok.IsSuccessStatusCode, "A plain call without id or target failed.");
            using (var failed = await Post(new("call", "fails", arguments)))
                Check(failed.StatusCode == HttpStatusCode.BadRequest && (await failed.Content.ReadAsStringAsync()).Contains("Fixture failure"), "A tool failure lost its message.");
            Check(executions == 2, "Calls did not run exactly once each.");
            Console.WriteLine("PASS: loopback authorization, browser-origin rejection, plain calls, and failure messages.");

            async Task<(int Exit, string Output, string Error)> Cli(IReadOnlyDictionary<string, string>? env, params string[] command)
            {
                var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                start.Environment["DOTNET_ROLL_FORWARD"] = "Major";
                start.Environment.Remove("RHDOCK_PID");
                foreach (var (key, value) in env ?? new Dictionary<string, string>()) start.Environment[key] = value;
                start.ArgumentList.Add(Path.GetFullPath(cli));
                foreach (var arg in command) start.ArgumentList.Add(arg);
                using var child = Process.Start(start)!;
                var output = child.StandardOutput.ReadToEndAsync();
                var error = child.StandardError.ReadToEndAsync();
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
                finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
                return (child.ExitCode, await output, await error);
            }

            var round = await Cli(null, "--connection", connection.FilePath, "call", "image");
            Check(round.Exit == 0, "CLI request failed: " + round.Error);
            using (var result = JsonDocument.Parse(round.Output))
            {
                var content = result.RootElement.GetProperty("content");
                var image = content[0].GetProperty("path").GetString()!;
                Check(Path.IsPathFullyQualified(image) && File.ReadAllBytes(image).SequenceEqual(Convert.FromBase64String("iVBORw0KGgo=")), "CLI lost the image bytes.");
                Check(!content[0].TryGetProperty("data", out _) && content[1].GetProperty("text").GetString() == "camera metadata", "CLI lost mixed image/text metadata.");
            }
            Console.WriteLine("PASS: CLI round trip writes images to files and keeps their metadata.");

            var instanceDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhDock", "host-tools", "connections");
            var catalog = JsonSerializer.Serialize(new
            {
                tools = new object[] { new { name = "image", description = "Fixture image", inputSchema = new { type = "object" }, annotations = new { readOnlyHint = true } } },
                resources = new object[] { new { uri = "rhino://fixture", name = "fixture" } },
                resourceTemplates = Array.Empty<object>(),
            });
            using (var instance = new HostConnection(instanceDirectory, (request, _) => Task.FromResult(request.Method switch
            {
                "status" => JsonSerializer.Serialize(new { pid = Environment.ProcessId, document = 1 }),
                "catalog" => catalog,
                "resource" => JsonSerializer.Serialize(new { contents = new[] { new { uri = request.Name, text = "fixture resource" } } }),
                _ when request.Name == "image" => "{\"content\":[{\"type\":\"image\",\"mimeType\":\"image/png\",\"data\":\"iVBORw0KGgo=\"}]}",
                _ when request.Name == "fails" => throw new InvalidOperationException("Fixture failure"),
                _ => JsonSerializer.Serialize(new { source = request.Source, content = new[] { new { type = "text", text = "source=" + request.Source } } }),
            }), publishInstance: true))
            {
                var pid = new Dictionary<string, string> { ["RHDOCK_PID"] = Environment.ProcessId.ToString() };
                var discovered = await Cli(null, "instances");
                Check(discovered.Exit == 0 && discovered.Output.Contains($"\"pid\": {Environment.ProcessId}", StringComparison.Ordinal), "Live instance was not discovered: " + discovered.Output + discovered.Error);
                Check(!discovered.Output.Contains("token", StringComparison.Ordinal), "Discovery exposed a credential.");
                var plain = await Cli(pid, "call", "mutate", "--source", "fixture-chat");
                Check(plain.Exit == 0 && plain.Output.Contains("source=fixture-chat", StringComparison.Ordinal), "Call without --pid lost the instance or source: " + plain.Error);
                var legacy = await Cli(null, "--pid", Environment.ProcessId.ToString(), "call", "mutate", "--target", "old", "--request-id", Guid.NewGuid().ToString());
                Check(legacy.Exit == 0, "Older --pid/--target/--request-id commands stopped working: " + legacy.Error);
                Console.WriteLine("PASS: CLI finds the instance without --pid, keeps source labels, and accepts older flags.");

                // The MCP server, as an agent starts it.
                var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                start.Environment["DOTNET_ROLL_FORWARD"] = "Major";
                start.Environment["RHDOCK_PID"] = Environment.ProcessId.ToString();
                start.Environment["RHDOCK_SOURCE"] = "mcp-chat";
                start.ArgumentList.Add(Path.GetFullPath(cli));
                start.ArgumentList.Add("mcp");
                using var server = Process.Start(start)!;
                _ = server.StandardError.ReadToEndAsync();
                var nextId = 0;
                async Task<JsonElement> Rpc(string method, object? parameters = null)
                {
                    var id = ++nextId;
                    await server.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
                    await server.StandardInput.FlushAsync();
                    while (true)
                    {
                        var line = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) ?? throw new Exception("MCP server closed its output.");
                        var reply = JsonSerializer.Deserialize<JsonElement>(line);
                        if (reply.TryGetProperty("id", out var got) && got.GetInt32() == id) return reply;
                    }
                }
                try
                {
                    var init = await Rpc("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "smoke", version = "1" } });
                    Check(init.GetProperty("result").GetProperty("protocolVersion").GetString() == "2025-06-18"
                        && init.GetProperty("result").GetProperty("instructions").GetString()!.Contains("rhdock_state"), "MCP initialize lost version or instructions.");
                    await server.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
                    var tools = (await Rpc("tools/list")).GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
                    Check(tools.Contains("image") && tools.Contains("rhdock_instances") && tools.Contains("rhdock_guide"), "MCP tools/list lost the Rhino catalog: " + string.Join(",", tools));
                    var guide = (await Rpc("tools/call", new { name = "rhdock_guide", arguments = new { } })).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
                    Check(guide.Contains("## Script contract") && guide.Contains("Item Colors") && guide.Contains("rhdock_open_repository")
                        && guide.Contains("ref bool Done") && guide.Contains("ComponentIndex"), "rhdock_guide lost the guide.");
                    var guideResource = (await Rpc("resources/read", new { uri = "rhdock://guide" })).GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString();
                    Check(guideResource == guide, "The rhdock://guide resource differs from rhdock_guide.");
                    Check(init.GetProperty("result").GetProperty("instructions").GetString()!.Contains("rhdock_guide"), "MCP instructions do not point to rhdock_guide.");
                    var picture = (await Rpc("tools/call", new { name = "image", arguments = new { } })).GetProperty("result").GetProperty("content")[0];
                    Check(picture.GetProperty("type").GetString() == "image" && picture.GetProperty("data").GetString() == "iVBORw0KGgo=", "MCP did not return the image natively.");
                    var sourced = (await Rpc("tools/call", new { name = "mutate", arguments = new { value = 1 } })).GetProperty("result");
                    Check(sourced.GetProperty("content")[0].GetProperty("text").GetString() == "source=mcp-chat", "MCP lost RHDOCK_SOURCE.");
                    var failed = (await Rpc("tools/call", new { name = "fails", arguments = new { } })).GetProperty("result");
                    Check(failed.GetProperty("isError").GetBoolean() && failed.GetProperty("content")[0].GetProperty("text").GetString() == "Fixture failure", "MCP lost a tool failure.");
                    var read = (await Rpc("resources/read", new { uri = "rhino://fixture" })).GetProperty("result").GetProperty("contents")[0];
                    Check(read.GetProperty("text").GetString() == "fixture resource", "MCP resources/read failed.");
                    var listed = (await Rpc("tools/call", new { name = "rhdock_instances", arguments = new { } })).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
                    Check(listed.Contains("\"current\":true"), "rhdock_instances did not mark the bound instance: " + listed);
                    Check((await Rpc("ping")).TryGetProperty("result", out _), "MCP ping failed.");
                }
                finally { server.StandardInput.Close(); if (!server.WaitForExit(5000)) server.Kill(true); }
                Console.WriteLine("PASS: MCP server initialize, catalog, guide, native images, errors, resources, instances and ping against a live endpoint.");

                instance.Dispose();
                var revoked = await Cli(null, "--pid", Environment.ProcessId.ToString(), "status");
                Check(revoked.Exit != 0, "Disabled instance remained available.");
            }

            using var other = new HostConnection(folder, (_, _) => Task.FromResult("{}"));
            using (var crossChat = await client.PostAsync(other.Endpoint, new StringContent("{}"))) Check(crossChat.StatusCode == HttpStatusCode.Forbidden, "A different capability's credential was accepted.");
            var path = connection.FilePath;
            connection.Dispose();
            Check(!connection.Connected && !File.Exists(path) && connection.Cancellation.IsCancellationRequested, "Disconnect did not revoke credentials and pending work.");

            using (var owner = new HostFixture(folder))
            {
                var another = new AgentHost();
                another.SetMode("plan");
                Check(another.HostConnected, "A different chat did not share the instance grant.");
                owner.Host.Stop();
                Check(another.HostConnected && owner.Connection.Connected, "Stopping a harness revoked the instance grant.");
                another.ToggleHostConnection();
                Check(!another.HostConnected && !owner.Host.HostConnected, "Disabling the instance left another chat connected.");
                another.Stop();
                owner.Host.ToggleHostConnection();
                Check(owner.Host.HostConnected, "Re-enabling the instance failed.");
                AgentHost.Shutdown();
                Check(!owner.Host.HostConnected, "Shutdown retained an instance grant.");
            }
            Console.WriteLine("PASS: instance access shared across chats and permission modes; harness disposal preserves access; switch revokes it globally.");

            var cardHost = AgentHost.Current;
            var source = JsonSerializer.SerializeToElement(cardHost.Snapshot()).GetProperty("viewId").GetString();
            AgentHost.RecordInstanceTool(source, "image", "Completed", "{}", "source-test",
                "{\"content\":[{\"type\":\"image\",\"mimeType\":\"image/png\",\"data\":\"iVBORw0KGgo=\"}]}");
            var card = JsonSerializer.SerializeToElement(cardHost.Snapshot()).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("callId").GetString() == "host:source-test");
            Check(card.GetProperty("images").GetArrayLength() == 1, "Instance tool result lost its source conversation image.");
            Check(JsonSerializer.SerializeToElement(new AgentHost().Snapshot()).GetProperty("items").GetArrayLength() == 0, "Tool record leaked to a different conversation.");
            AgentHost.Shutdown();
            Console.WriteLine("PASS: source labels route tool/image cards to their conversation without sharing transcripts.");

            using (var fake = new AgentHostChecks.Fake(Path.Combine(folder, "source.txt")))
            {
                var host = new AgentHost(_ => fake);
                HostConnection? grant = null;
                AgentHost.CreateHostConnection = () => grant = new HostConnection(Path.Combine(folder, "grant"), (_, _) => Task.FromResult("{}"));
                async Task Until(Func<bool> condition)
                {
                    for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(20);
                    Check(condition(), "Prompt instruction fixture timed out.");
                }
                try
                {
                    host.Connect(folder);
                    await Until(() => JsonSerializer.SerializeToElement(host.Snapshot()).GetProperty("status").GetString() == "ready");
                    host.ToggleHostConnection();
                    using var credential = JsonDocument.Parse(File.ReadAllText(grant!.FilePath));
                    host.Prompt(folder, "hold", [("selection", "chosen objects")], [], []);
                    await Until(() => fake.Holding);
                    Check(fake.LastPrompt!.Context.Select(c => c.Name).SequenceEqual(["selection"]), "The prompt carried context the user did not add.");
                    Check(!fake.LastPrompt.Tagged().Contains(credential.RootElement.GetProperty("token").GetString()!, StringComparison.Ordinal), "A credential leaked into model context.");
                    fake.Finish.TrySetResult(new TurnResult("end_turn", null));
                }
                finally { host.Stop(); AgentHost.RevokeHostConnections(); AgentHost.CreateHostConnection = null; }
            }
            Console.WriteLine("PASS: prompts carry only the context the user added; no hidden instructions or credentials.");

            object? Parse(string type, PortAccess access, string json) => HostInput.Parse(type, access, JsonSerializer.Deserialize<JsonElement>(json));
            Check(Parse("System.Double", PortAccess.Item, "1") is double d && d == 1, "JSON integer did not fit a double Port.");
            Check(Parse("System.Int32", PortAccess.List, "[1,2]") is int[] ints && ints.SequenceEqual(new[] { 1, 2 }), "List was not preserved whole.");
            Check(Parse("System.String", PortAccess.Item, "\"\"") is "", "An empty string was cleared.");
            foreach (var fixture in new[] { ("System.Int32", PortAccess.Item, "1.5"), ("System.Double", PortAccess.Item, "\"NaN\""), ("System.Boolean", PortAccess.Item, "\"false\""), ("System.Int32", PortAccess.List, "[1,\"2\"]"), ("Script.OwnType", PortAccess.Item, "{}") })
            {
                try { Parse(fixture.Item1, fixture.Item2, fixture.Item3); throw new Exception("Invalid input was accepted."); }
                catch (ArgumentException) { }
            }
            Console.WriteLine("PASS: strict scalar/list input boundary, empty strings, and Script-type rejection.");
        }
        finally
        {
            // Connection outcome cleanup can still be draining cancelled requests.
            for (var attempt = 0; ; attempt++)
            {
                try { if (Directory.Exists(folder)) Directory.Delete(folder, true); break; }
                catch (IOException) when (attempt < 20) { await Task.Delay(100); }
            }
        }
    }

    private sealed class Services : IServiceProvider { public object? GetService(Type type) => null; }

    [McpServerToolType]
    private static class BindingFixture
    {
        [McpServerTool("fixture_json", "JSON fixture", true, false)]
        public static IToolResult Echo(JsonElement value) => ToolResult.Success(ContentBlock.CreateText(value.ValueKind.ToString()));

        [McpServerTool("fixture_layout", "Layout fixture", false, false)]
        public static IToolResult Layout(SectionLayout section) => ToolResult.Success(ContentBlock.CreateJson(section));
    }

    private sealed class HostFixture : IDisposable
    {
        internal AgentHost Host { get; } = new();
        internal HostConnection Connection { get; }
        public HostFixture(string folder)
        {
            HostConnection? connection = null;
            AgentHost.CreateHostConnection = () => connection = new HostConnection(folder, (_, _) => Task.FromResult("{}"));
            Host.ToggleHostConnection();
            Connection = connection ?? throw new Exception("Fixture host did not connect.");
        }
        public void Dispose() { Host.Stop(); AgentHost.RevokeHostConnections(); AgentHost.CreateHostConnection = null; }
    }
}
