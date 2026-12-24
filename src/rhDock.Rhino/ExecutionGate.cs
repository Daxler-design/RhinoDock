using System.Diagnostics;

namespace rhDock.Rhino;

/// <summary>
/// Serializes host tool calls with a bounded wait. A caller that cannot enter gets a readable error naming the call that holds the
/// gate, instead of queueing behind it forever. No RhinoCommon reference, so offline checks exercise it directly.
/// </summary>
internal sealed class ExecutionGate
{
    private readonly SemaphoreSlim slot = new(1, 1);
    private readonly TimeSpan poll;
    private string? holder;
    private long since;

    public ExecutionGate(TimeSpan poll) => this.poll = poll;

    /// <summary>The tool that holds the gate, or null.</summary>
    public string? Holder => Volatile.Read(ref holder);

    /// <summary>How long the current holder has held the gate.</summary>
    public TimeSpan HeldFor => Holder is null ? TimeSpan.Zero : Stopwatch.GetElapsedTime(Interlocked.Read(ref since));

    /// <summary>
    /// Waits for the gate. Between polls, <paramref name="blocked"/> may name why waiting cannot succeed (for example a Rhino command
    /// waiting for input); the wait then ends at once with that reason. Otherwise it ends after <paramref name="timeout"/>.
    /// </summary>
    public async Task<IDisposable> EnterAsync(string owner, TimeSpan timeout, Func<CancellationToken, Task<string?>> blocked, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (await slot.WaitAsync(poll, ct).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref since, Stopwatch.GetTimestamp());
                Volatile.Write(ref holder, owner);
                return new Lease(this);
            }
            var reason = await blocked(ct).ConfigureAwait(false);
            if (reason is not null || Stopwatch.GetElapsedTime(started) >= timeout)
                throw new InvalidOperationException(Busy(reason));
        }
    }

    /// <summary>A readable description of what holds the gate, with an optional reason.</summary>
    public string Busy(string? reason)
    {
        var current = Holder;
        var text = current is null ? "Rhino is busy." : $"Rhino is busy: {current} has been running for {(int)HeldFor.TotalSeconds} s.";
        return reason is null ? text + " Try again when it finishes." : text + " " + reason;
    }

    private void Release()
    {
        Volatile.Write(ref holder, null);
        slot.Release();
    }

    private sealed class Lease(ExecutionGate gate) : IDisposable
    {
        private int released;
        public void Dispose() { if (Interlocked.Exchange(ref released, 1) == 0) gate.Release(); }
    }
}
