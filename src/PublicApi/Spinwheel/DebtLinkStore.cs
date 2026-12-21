using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Process-wide, thread-safe store for the debt manager's own state:
/// <list type="bullet">
/// <item>the shopper → Spinwheel <c>userId</c> link (a shopper links once, by JWT identity); and</item>
/// <item>the per-user coordination that keeps balance refreshes to one in-flight refresh per user
/// (a per-user turnstile plus the in-flight <c>extRequestId</c>).</item>
/// </list>
/// Registered as a singleton so it lives for the life of the process. The app is designed to run
/// for weeks without a restart, so in-process state is the right fit: a shopper links once and every
/// later request in the process sees the link, and the in-flight-refresh coordination is inherently
/// per-process (a database would not help a single process pick up its own in-flight refresh).
/// </summary>
public sealed class DebtLinkStore
{
    private readonly ConcurrentDictionary<string, string> _links =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _refreshTurns =
        new(StringComparer.Ordinal);

    // userId -> the extRequestId of the refresh currently believed to be in flight for that user.
    private readonly ConcurrentDictionary<string, string> _inFlightRefresh =
        new(StringComparer.Ordinal);

    /// <summary>Link (or re-link) a shopper to their Spinwheel user id. Idempotent upsert.</summary>
    public void Link(string callerId, string spinwheelUserId) =>
        _links[callerId] = spinwheelUserId;

    /// <summary>Resolve the Spinwheel user id a shopper has linked, if any.</summary>
    public bool TryGetUserId(string callerId, out string spinwheelUserId) =>
        _links.TryGetValue(callerId, out spinwheelUserId!);

    /// <summary>
    /// The per-user turnstile used to serialize the decision to start or adopt a refresh, so two
    /// concurrent requests for one user never start two refreshes.
    /// </summary>
    public SemaphoreSlim GetRefreshTurn(string spinwheelUserId) =>
        _refreshTurns.GetOrAdd(spinwheelUserId, static _ => new SemaphoreSlim(1, 1));

    /// <summary>The extRequestId of the user's in-flight refresh, if one is believed to be running.</summary>
    public bool TryGetInFlightRefresh(string spinwheelUserId, out string extRequestId) =>
        _inFlightRefresh.TryGetValue(spinwheelUserId, out extRequestId!);

    /// <summary>Record the extRequestId as the user's in-flight refresh.</summary>
    public void SetInFlightRefresh(string spinwheelUserId, string extRequestId) =>
        _inFlightRefresh[spinwheelUserId] = extRequestId;

    /// <summary>Clear the in-flight refresh once it has reached a terminal state.</summary>
    public void ClearInFlightRefresh(string spinwheelUserId) =>
        _inFlightRefresh.TryRemove(spinwheelUserId, out _);
}
