using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace rhDock.Agents;

/// <summary>One request to the running Rhino: status, catalog, tools, describe, call, resources, or resource. <c>Source</c> names the panel conversation to show a call in.</summary>
public sealed record HostRequest(string Method, string? Name = null, JsonElement Arguments = default, string? Id = null, string? Source = null);

/// <summary>A revocable loopback capability. No credential enters the repository or model prompt.</summary>
public sealed class HostConnection : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stopped = new();
    private readonly Func<HostRequest, CancellationToken, Task<string>> dispatch;
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private int disposed;
    private const int MaxRequestBytes = 4 * 1024 * 1024;
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);
    public string FilePath { get; }
    public string Endpoint { get; }
    public bool Connected => Volatile.Read(ref disposed) == 0;
    public CancellationToken Cancellation => stopped.Token;

    public HostConnection(string directory, Func<HostRequest, CancellationToken, Task<string>> dispatch, bool publishInstance = false)
    {
        this.dispatch = dispatch;
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // Reserve a free port, then retry the listener bind if another process wins the gap.
        for (var attempt = 0; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Endpoint = $"http://localhost:{port}/";
            listener.Prefixes.Clear();
            listener.Prefixes.Add(Endpoint);
            try { listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 4) { }
        }
        FilePath = Path.Combine(directory, publishInstance ? $"pid-{Environment.ProcessId}.json" : Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var options = new FileStreamOptions { Mode = publishInstance ? FileMode.Create : FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            using (var file = new FileStream(FilePath, options)) JsonSerializer.Serialize(file,
                new { endpoint = Endpoint, token, pid = process.Id, started = process.StartTime.ToUniversalTime().Ticks }, Json);
            _ = Listen();
        }
        catch { listener.Close(); throw; }
    }

    private async Task Listen()
    {
        while (Connected)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
            _ = Respond(context);
        }
    }

    private async Task Respond(HttpListenerContext context)
    {
        try
        {
            var request = context.Request;
            if (!Connected || request.HttpMethod != "POST" || request.RawUrl != "/"
                || request.Headers["Host"] != new Uri(Endpoint).Authority || request.Headers["Origin"] is not null
                || request.Headers["Authorization"] != "Bearer " + token)
            { context.Response.StatusCode = 403; return; }
            using var body = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await request.InputStream.ReadAsync(buffer, Cancellation).ConfigureAwait(false)) > 0)
            {
                if (body.Length + read > MaxRequestBytes) { context.Response.StatusCode = 413; return; }
                body.Write(buffer, 0, read);
            }
            var message = JsonSerializer.Deserialize<HostRequest>(body.ToArray(), Json) ?? throw new InvalidDataException("Missing request.");
            if (message.Id is null) message = message with { Id = Guid.NewGuid().ToString("N") };
            var json = await dispatch(message, Cancellation).ConfigureAwait(false);
            Cancellation.ThrowIfCancellationRequested();
            context.Response.ContentType = "application/json; charset=utf-8";
            var bytes = Encoding.UTF8.GetBytes(json);
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                context.Response.StatusCode = ex is OperationCanceledException ? 410 : 400;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { error = ex is OperationCanceledException ? "rhDock connection was revoked." : ex.Message }, Json);
                await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            }
            catch (Exception writeError) when (writeError is IOException or HttpListenerException or ObjectDisposedException) { }
        }
        finally { context.Response.Close(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopped.Cancel();
        listener.Close();
        try { File.Delete(FilePath); }
        catch (IOException) { }
    }
}
