using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Persistence for <see cref="BillingClaim"/> rows. Every method leaves nothing tracked, so each call sees
/// (and competes on) the stored row rather than a copy cached by the current unit of work.
/// </summary>
public interface IBillingClaimStore
{
    /// <summary>
    /// Inserts the claim. Returns false when a claim with the same reference already exists — the refusal
    /// comes from the store's primary key, not from a read made beforehand.
    /// </summary>
    Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken cancellationToken);

    /// <summary>Reads the current stored claim, or null when there is none.</summary>
    Task<BillingClaim?> FindAsync(string reference, CancellationToken cancellationToken);

    /// <summary>
    /// Applies <paramref name="change"/> and saves it, provided the stored claim is still the one that was read
    /// (same claim token). Returns false when it has been released or taken over since.
    /// </summary>
    Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken);

    /// <summary>Deletes the claim so the operation can be attempted again. A claim that is already gone, or was taken over, is left alone.</summary>
    Task ReleaseAsync(BillingClaim claim, CancellationToken cancellationToken);
}
