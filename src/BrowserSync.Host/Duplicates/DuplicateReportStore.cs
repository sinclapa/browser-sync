using System.Collections.Concurrent;
using BrowserSync.Core.Sync;

namespace BrowserSync.Host.Duplicates;

/// <summary>Holds the most recent duplicate-bookmark findings per connected client (see
/// <see cref="DuplicateBookmarkFinder"/>), so the tray's "Remove detected duplicates" action
/// can act on them without re-requesting a snapshot.</summary>
public sealed class DuplicateReportStore
{
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<DuplicateNodeGroup>> _byClient = new();

    private readonly ConcurrentDictionary<Guid, int> _versions = new();

    public void Set(Guid clientId, IReadOnlyList<DuplicateNodeGroup> groups)
    {
        _byClient[clientId] = groups;
        _versions.AddOrUpdate(clientId, 1, (_, v) => v + 1);
    }

    /// <summary>Changes on every new report, so a caller can tell fresh findings from old ones.</summary>
    public int Version(Guid clientId) => _versions.GetValueOrDefault(clientId);

    public IReadOnlyList<DuplicateNodeGroup> Get(Guid clientId) =>
        _byClient.TryGetValue(clientId, out var groups) ? groups : [];

    public IReadOnlyDictionary<Guid, IReadOnlyList<DuplicateNodeGroup>> Snapshot() =>
        new Dictionary<Guid, IReadOnlyList<DuplicateNodeGroup>>(_byClient);
}
