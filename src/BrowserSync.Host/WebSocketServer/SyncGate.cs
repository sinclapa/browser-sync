namespace BrowserSync.Host.WebSocketServer;

/// <summary>
/// Lets one message at a time touch canonical state, across all connections. Reconciliation
/// reads the store, decides, then writes; two browsers doing that at once each concluded "nobody
/// has this bookmark yet" and both adopted it, producing duplicates. Must be a DI singleton.
/// </summary>
public sealed class SyncGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task RunAsync(Func<Task> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await work();
        }
        finally
        {
            _gate.Release();
        }
    }
}
