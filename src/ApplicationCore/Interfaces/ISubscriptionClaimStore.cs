using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <param name="Acquired">True when this caller now owns the claim.</param>
/// <param name="OwnerToken">Proof of ownership; only meaningful when acquired.</param>
/// <param name="Status">The status of the claim that is in the way, when not acquired.</param>
public record ClaimAttempt(bool Acquired, Guid OwnerToken, SubscriptionClaimStatus Status);

public interface ISubscriptionClaimStore
{
    /// <summary>
    /// Atomically claims <paramref name="key"/>. A claim nobody has touched for
    /// <paramref name="lease"/> may be taken over, by exactly one caller.
    /// </summary>
    Task<ClaimAttempt> TryAcquireAsync(string key, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>Records that the write under this claim may or may not have happened.</summary>
    Task MarkUnknownAsync(string key, Guid ownerToken, CancellationToken cancellationToken);

    Task ReleaseAsync(string key, Guid ownerToken, CancellationToken cancellationToken);
}
