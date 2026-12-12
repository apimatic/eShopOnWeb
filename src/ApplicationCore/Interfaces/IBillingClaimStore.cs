using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Durable claims that guard billing-provider writes. Every method is atomic at the store:
/// <see cref="TryAddAsync{TClaim}"/> is refused for an existing key, and <see cref="TryUpdateAsync{TClaim}"/> /
/// <see cref="TryRemoveAsync{TClaim}"/> are refused when the claim changed since it was read.
/// </summary>
public interface IBillingClaimStore
{
    /// <summary>Inserts the claim; returns false when a claim with the same key already exists.</summary>
    Task<bool> TryAddAsync<TClaim>(TClaim claim, CancellationToken cancellationToken) where TClaim : BillingClaim;

    Task<TClaim?> FindAsync<TClaim>(string key, CancellationToken cancellationToken) where TClaim : BillingClaim;

    /// <summary>
    /// Applies <paramref name="mutate"/> to the claim as read and saves it; returns false when another caller
    /// changed or removed the claim in the meantime (optimistic concurrency on <see cref="BillingClaim.Version"/>).
    /// </summary>
    Task<bool> TryUpdateAsync<TClaim>(TClaim claim, Action<TClaim> mutate, CancellationToken cancellationToken) where TClaim : BillingClaim;

    /// <summary>Releases the claim; returns false when another caller changed or removed it in the meantime.</summary>
    Task<bool> TryRemoveAsync<TClaim>(TClaim claim, CancellationToken cancellationToken) where TClaim : BillingClaim;
}
