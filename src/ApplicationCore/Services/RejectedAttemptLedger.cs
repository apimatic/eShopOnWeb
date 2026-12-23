using System;
using System.Collections.Concurrent;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Remembers, for a short while, how many times the billing system definitively refused a given
/// subscribe attempt.
/// </summary>
/// <remarks>
/// The billing system's duplicate-request protection also consumes the token of a request it
/// REFUSED: re-sending the same token is answered "duplicate" instead of being evaluated again.
/// A refusal means nothing was created, so the next attempt may - and must - use a new token.
/// Counting refusals lets the token rotate after each one while staying deterministic for
/// requests that are genuinely concurrent. The ledger is per process: another API instance that
/// has not seen the refusal keeps the old token until the duplicate window rolls over, which
/// costs that caller a short-lived 409 but can never create a second subscription.
/// </remarks>
public sealed class RejectedAttemptLedger
{
    private const int PruneThreshold = 2048;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _retention;

    public RejectedAttemptLedger() : this(TimeProvider.System, TimeSpan.FromMinutes(10))
    {
    }

    public RejectedAttemptLedger(TimeProvider timeProvider, TimeSpan retention)
    {
        _timeProvider = timeProvider;
        _retention = retention;
    }

    public int GetRejectionCount(string attemptKey)
    {
        return _entries.TryGetValue(attemptKey, out var entry) && entry.ExpiresAt > _timeProvider.GetUtcNow()
            ? entry.Count
            : 0;
    }

    public void RecordRejection(string attemptKey)
    {
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now + _retention;

        _entries.AddOrUpdate(attemptKey,
            _ => new Entry(1, expiresAt),
            (_, existing) => existing.ExpiresAt > now ? new Entry(existing.Count + 1, expiresAt) : new Entry(1, expiresAt));

        if (_entries.Count > PruneThreshold)
        {
            foreach (var pair in _entries)
            {
                if (pair.Value.ExpiresAt <= now)
                {
                    _entries.TryRemove(pair);
                }
            }
        }
    }

    private sealed record Entry(int Count, DateTimeOffset ExpiresAt);
}
