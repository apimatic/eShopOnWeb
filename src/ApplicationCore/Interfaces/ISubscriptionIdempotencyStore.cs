using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public enum SubscriptionIdempotencyStatus
{
    Started = 0,
    Completed = 1
}

public sealed record SubscriptionIdempotencyResult(
    string Key,
    SubscriptionIdempotencyStatus Status,
    long? RemoteId);

/// <summary>
/// Persists one operation per key. Use distinct, stable keys for customer and subscription operations.
/// Keys are case-sensitive, nonblank, at most 200 characters, and must not end in a space.
/// </summary>
public interface ISubscriptionIdempotencyStore
{
    /// <summary>
    /// Atomically records Started before calling the remote service. False means the key already exists,
    /// including when its previous outcome is unknown; it must not be automatically retried.
    /// </summary>
    Task<bool> TryStartAsync(string key, CancellationToken cancellationToken);

    Task<SubscriptionIdempotencyResult?> GetAsync(string key, CancellationToken cancellationToken);

    /// <summary>Changes Started to Completed once. False means the key is missing or no longer Started.</summary>
    Task<bool> CompleteAsync(string key, long remoteId, CancellationToken cancellationToken);
}
