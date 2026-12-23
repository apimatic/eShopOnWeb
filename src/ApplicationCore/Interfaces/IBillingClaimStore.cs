using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Stores <see cref="BillingClaim"/>s with the two guarantees the subscription flow relies on:
/// an insert is refused when the key already exists, and an update or delete is refused when the row
/// changed since it was read.
/// </summary>
public interface IBillingClaimStore
{
    /// <returns>False when a claim with the same key already exists.</returns>
    Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken);

    Task<BillingClaim?> FindAsync(string id, CancellationToken cancellationToken);

    /// <returns>False when the claim was changed or removed by someone else since it was read.</returns>
    Task<bool> TryUpdateAsync(BillingClaim claim, CancellationToken cancellationToken);

    /// <returns>False when the claim was changed or removed by someone else since it was read.</returns>
    Task<bool> TryDeleteAsync(BillingClaim claim, CancellationToken cancellationToken);
}
