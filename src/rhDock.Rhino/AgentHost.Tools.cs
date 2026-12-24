using System.Text.Json;
using rhDock.Agents;

namespace rhDock.Rhino;

internal sealed partial class AgentHost
{
    internal static Func<HostConnection>? CreateHostConnection { get; set; }
    private static HostConnection? hostConnection;
    private static string? hostConnectionError;
    internal bool HostConnected => hostConnection?.Connected == true;

    public void ToggleHostConnection()
    {
        if (HostConnected) RevokeHostConnections();
        else
        {
            try
            {
                hostConnection?.Dispose();
                hostConnection = CreateHostConnection?.Invoke()
                    ?? throw new InvalidOperationException("Host tools are unavailable in this process.");
                hostConnectionError = null;
            }
            catch (Exception ex) { hostConnectionError = ex.Message; }
        }
        foreach (var host in OpenHosts()) host.Changed();
        Changed();
    }

    internal static void RevokeHostConnections()
    {
        hostConnection?.Dispose();
        hostConnection = null;
        hostConnectionError = null;
        foreach (var host in OpenHosts()) host.Changed();
    }

    /// <summary>Turns on host access for this Rhino, as at plug-in load. Agents reach it through the rhdock MCP server or CLI.</summary>
    internal static void EnableHostConnection()
    {
        if (hostConnection?.Connected == true || CreateHostConnection is null) return;
        try { hostConnection = CreateHostConnection(); hostConnectionError = null; }
        catch (Exception ex) { hostConnectionError = ex.Message; HostLog.Write("host access: " + ex.Message); }
    }

    internal static void RecordInstanceTool(string? source, string name, string status, string detail, string callId, string? result = null)
    {
        HostLog.Write($"host-tool pid={Environment.ProcessId} source={JsonSerializer.Serialize(source ?? "external")} request={callId} tool={name} status={status}");
        var owner = OpenHosts().FirstOrDefault(h => h.viewId == source && !h.disposed);
        owner?.RecordHostTool(name, status, detail, callId, result);
    }

    internal void RecordHostTool(string name, string status, string detail, string callId, string? result = null)
    {
        lock (gate)
        {
            var item = items.FindLast(i => i.ToolCallId == "host:" + callId);
            if (item is null) Add(item = new Item { Id = NextId(), Kind = "tool", ToolCallId = "host:" + callId, Title = name, ToolKind = "Execute" });
            item.Status = status;
            item.Detail = detail;
            if (result is not null)
            {
                using var json = JsonDocument.Parse(result);
                if (json.RootElement.TryGetProperty("content", out var content))
                    foreach (var block in content.EnumerateArray())
                        if (block.TryGetProperty("type", out var type) && type.GetString() == "image"
                            && block.TryGetProperty("data", out var data) && block.TryGetProperty("mimeType", out var mime))
                        {
                            var id = NextId();
                            Remember(id, mime.GetString()!, data.GetString()!);
                            item.Images = [.. item.Images, id];
                        }
            }
        }
        Changed();
    }
}
