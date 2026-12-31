using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Stores billing claims. Every change is atomic: of two competing callers exactly one gets true.</summary>
public interface IBillingClaimStore
{
    Task<BillingClaim?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <returns>False when the key is already claimed.</returns>
    Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken = default);

    /// <returns>False when somebody else changed or removed the claim since it was read.</returns>
    Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken = default);

    /// <returns>False when somebody else changed or removed the claim since it was read.</returns>
    Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken = default);
}
