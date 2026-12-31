using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Persists <see cref="BillingClaim"/>s. Each call commits on its own, independently of the caller's unit of work.
/// The updates take no cancellation token: a claim whose fate is uncertain would block its key until it expires.
/// </summary>
public interface IBillingClaimStore
{
    /// <returns>The new claim, or null when the store refused it because the key is already claimed.</returns>
    Task<BillingClaim?> TryClaimAsync(string id);

    Task<BillingClaim?> FindAsync(string id, CancellationToken cancellationToken);

    /// <returns>The claim under its new holder, or null when it changed since <paramref name="claim"/> was read.</returns>
    Task<BillingClaim?> TryTakeOverAsync(BillingClaim claim);

    /// <summary>Records the created resource. Does nothing when the claim has since changed hands or is gone.</summary>
    Task CompleteAsync(BillingClaim claim, string providerId);

    /// <inheritdoc cref="CompleteAsync"/>
    Task MarkOutcomeUnknownAsync(BillingClaim claim);

    /// <summary>Removes the claim so the write can be attempted again.</summary>
    Task ReleaseAsync(BillingClaim claim);
}
