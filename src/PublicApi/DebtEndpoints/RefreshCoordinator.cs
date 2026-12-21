using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Tracks the in-flight balance refresh for each shopper so that, while a refresh is still
/// running, a repeated request (including the mobile app's automatic retry) resumes the same
/// Spinwheel refresh rather than starting a new one. There is at most one entry per Spinwheel
/// user, and entries are removed when the refresh finishes, so memory stays bounded across the
/// weeks the process runs.
/// </summary>
public class RefreshCoordinator
{
    /// <summary>
    /// A refresh older than this is treated as abandoned (e.g. the shopper never came back to
    /// collect it) and replaced by a fresh one, so a stuck refresh can never wedge a user forever.
    /// </summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, RefreshEntry> _byUser = new();

    /// <summary>
    /// Returns the active refresh for the user, creating a not-yet-started one when there is none
    /// (or when the existing one is stale).
    /// </summary>
    public RefreshEntry GetOrCreate(string spinwheelUserId)
    {
        while (true)
        {
            if (_byUser.TryGetValue(spinwheelUserId, out var existing))
            {
                if (DateTimeOffset.UtcNow - existing.StartedAt < MaxAge)
                    return existing;

                // Stale: drop it and fall through to create a fresh one.
                _byUser.TryRemove(new KeyValuePair<string, RefreshEntry>(spinwheelUserId, existing));
            }

            var fresh = new RefreshEntry(Guid.NewGuid().ToString());
            if (_byUser.TryAdd(spinwheelUserId, fresh))
                return fresh;
        }
    }

    /// <summary>Removes the given refresh once it has completed.</summary>
    public void Complete(string spinwheelUserId, RefreshEntry entry) =>
        _byUser.TryRemove(new KeyValuePair<string, RefreshEntry>(spinwheelUserId, entry));
}

/// <summary>
/// One shopper's in-flight refresh. The external request ID is fixed for the life of the entry so
/// repeated polls address the same Spinwheel refresh, and <see cref="EnsureStartedAsync"/> starts
/// it exactly once even under concurrent requests.
/// </summary>
public class RefreshEntry
{
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private bool _started;

    public RefreshEntry(string extRequestId)
    {
        ExtRequestId = extRequestId;
        StartedAt = DateTimeOffset.UtcNow;
    }

    public string ExtRequestId { get; }
    public DateTimeOffset StartedAt { get; }

    /// <summary>Runs <paramref name="start"/> once; later callers reuse the already-started refresh.</summary>
    public async Task EnsureStartedAsync(Func<string, Task> start)
    {
        if (_started) return;
        await _startLock.WaitAsync();
        try
        {
            if (_started) return;
            await start(ExtRequestId);
            _started = true;
        }
        finally
        {
            _startLock.Release();
        }
    }
}
