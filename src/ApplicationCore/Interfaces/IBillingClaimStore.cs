using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <summary>Returns false when a claim with the same key is already held.</summary>
    Task<bool> TryAcquireAsync(BillingClaim claim);

    Task<BillingClaim?> GetAsync(string key);

    Task CompleteAsync(string key, string attemptReference, int? subscriptionId);

    /// <summary>Removes the claim, unless a newer attempt has since taken the key.</summary>
    Task ReleaseAsync(string key, string attemptReference);
}
