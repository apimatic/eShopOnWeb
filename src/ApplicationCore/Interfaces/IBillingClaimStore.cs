using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Ownership of a <see cref="BillingClaim"/>, plus what the claim looked like before it was taken.</summary>
/// <param name="Key">The claim key.</param>
/// <param name="Version">Proves ownership when the claim is later updated.</param>
/// <param name="PreviousStatus">Null when the claim did not exist yet.</param>
/// <param name="PreviousUpdatedAt">Null when the claim did not exist yet.</param>
public record BillingClaimLease(
    string Key,
    Guid Version,
    BillingClaimStatus? PreviousStatus,
    DateTimeOffset? PreviousUpdatedAt);

public interface IBillingClaimStore
{
    /// <summary>Takes the claim, or returns null when another request currently owns it.</summary>
    Task<BillingClaimLease?> TryAcquireAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Records the reference about to be sent to the billing provider.</summary>
    Task RecordReferenceAsync(BillingClaimLease lease, string reference, CancellationToken cancellationToken = default);

    /// <summary>Gives up ownership, leaving the claim in <paramref name="status"/>.</summary>
    /// <param name="lease">The lease returned by <see cref="TryAcquireAsync"/>.</param>
    /// <param name="status">The state to leave the claim in.</param>
    /// <param name="at">Overrides the settle time, so that an earlier unknown outcome keeps its original age.</param>
    /// <param name="cancellationToken">Cancels the store operation.</param>
    Task SettleAsync(BillingClaimLease lease, BillingClaimStatus status, DateTimeOffset? at = null, CancellationToken cancellationToken = default);

    /// <summary>Removes the claim because nothing was written to the billing provider.</summary>
    Task ReleaseAsync(BillingClaimLease lease, CancellationToken cancellationToken = default);
}
