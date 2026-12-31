using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Durable claims that stop the same billing write being made twice. Every call is its own unit of work.
/// </summary>
public interface ISubscriptionClaimStore
{
    /// <returns>False when the claim is already held.</returns>
    Task<bool> TryAddAsync(BillingCustomerClaim claim, CancellationToken cancellationToken);

    /// <returns>False when the claim is already held.</returns>
    Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken);

    Task<BillingCustomerClaim?> FindCustomerClaimAsync(string customerReference, CancellationToken cancellationToken);
    Task<SubscriptionClaim?> FindSubscriptionClaimAsync(string customerReference, string planHandle, CancellationToken cancellationToken);

    Task UpdateAsync(BillingCustomerClaim claim);
    Task UpdateAsync(SubscriptionClaim claim);

    /// <summary>Removes the claim, unless it has since been replaced by another holder.</summary>
    Task ReleaseAsync(BillingCustomerClaim claim);

    /// <summary>Removes the claim, unless it has since been replaced by another holder.</summary>
    Task ReleaseAsync(SubscriptionClaim claim);
}
