using System.Collections.Concurrent;

namespace BrowserSync.Core.Sync;

/// <summary>
/// Remembers creates sent to a client but not yet acknowledged. Until the ack arrives there is no
/// mapping, so a snapshot built just before the create was applied looks as if the item is still
/// needed, and sending it again makes a real duplicate. Must be a DI singleton.
/// </summary>
public sealed class PendingCreateTracker
{
    /// <summary>After this a create is assumed to have failed and may be retried.</summary>
    public static readonly TimeSpan Expiry = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<(Guid ClientId, Guid CanonicalId), (DateTimeOffset SentAt, bool ChangedSince)> _pending = new();

    /// <summary>True if the create should be sent now; false if one is already on its way, in
    /// which case the item is noted as possibly having changed since.</summary>
    public bool TryBegin(Guid clientId, Guid canonicalId, DateTimeOffset now)
    {
        var key = (clientId, canonicalId);
        if (_pending.TryGetValue(key, out var sent) && now - sent.SentAt < Expiry)
        {
            _pending[key] = sent with { ChangedSince = true };
            return false;
        }

        _pending[key] = (now, false);
        return true;
    }

    /// <summary>Returns true if the item may have changed after the create was sent.</summary>
    public bool Complete(Guid clientId, Guid canonicalId) =>
        _pending.TryRemove((clientId, canonicalId), out var sent) && sent.ChangedSince;

    public void ClearClient(Guid clientId)
    {
        foreach (var key in _pending.Keys.Where(k => k.ClientId == clientId))
            _pending.TryRemove(key, out _);
    }
}
