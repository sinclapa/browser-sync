using BrowserSync.Core.Protocol;
using BrowserSync.Core.Sync;
using BrowserSync.Host.Hosting;
using BrowserSync.Host.WebSocketServer;

namespace BrowserSync.Host.Duplicates;

/// <summary>Finds and removes duplicates on request. Both steps work from a snapshot requested
/// there and then, never a stored one: a folder that was an empty copy minutes ago may since
/// have had a bookmark saved into it, and removing a folder removes its contents.</summary>
public sealed class DuplicateCleanup(
    ConnectionRegistry registry,
    DuplicateReportStore reports,
    ReconciliationHostedService reconciliation)
{
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Fresh findings per connected client. A client that doesn't answer in time is
    /// left out rather than represented by old data.</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<DuplicateNodeGroup>>> ScanAsync()
    {
        var before = registry.All.ToDictionary(c => c.ClientId, c => reports.Version(c.ClientId));
        await reconciliation.TriggerNowAsync();

        var deadline = DateTime.UtcNow + ScanTimeout;
        while (DateTime.UtcNow < deadline && before.Any(b => reports.Version(b.Key) == b.Value))
            await Task.Delay(50);

        return before
            .Where(b => reports.Version(b.Key) != b.Value)
            .ToDictionary(b => b.Key, b => reports.Get(b.Key));
    }

    /// <summary>Removes only what the user confirmed AND is still a duplicate right now.</summary>
    public async Task<int> RemoveAsync(IReadOnlyDictionary<Guid, IReadOnlyList<DuplicateNodeGroup>> confirmed)
    {
        var current = await ScanAsync();
        var removed = 0;
        foreach (var connection in registry.All)
        {
            if (!confirmed.TryGetValue(connection.ClientId, out var agreed) || !current.TryGetValue(connection.ClientId, out var latest))
                continue;

            var agreedIds = agreed.SelectMany(g => g.NativeIdsToRemove).ToHashSet();
            var ops = latest
                .SelectMany(g => g.NativeIdsToRemove)
                .Where(agreedIds.Contains)
                .Select(id => new SyncCommandOp { Op = SyncCommandOpKind.Remove, CanonicalId = Guid.Empty, NativeId = id })
                .ToList();
            if (ops.Count == 0)
                continue;

            await connection.SendAsync(new SyncCommandMessage { ClientId = connection.ClientId, BatchId = Guid.NewGuid(), Ops = ops }, CancellationToken.None);
            removed += ops.Count;
        }

        return removed;
    }
}
