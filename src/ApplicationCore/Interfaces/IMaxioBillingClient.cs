using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Low-level client for the Maxio Advanced Billing REST API. Implementations talk to Maxio
/// and translate its JSON contract; orchestration/idempotency logic lives above this interface.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>Reads site settings relevant to subscription creation.</summary>
    Task<MaxioSiteInfo> GetSiteInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists the products (plans) that belong to the given product family.</summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>Finds a customer by their unique application-assigned reference, or null when none exists.</summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>Creates a customer. Fails when the reference is already taken.</summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDetails details, CancellationToken cancellationToken = default);

    /// <summary>Lists all subscriptions (any state) belonging to a customer.</summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);

    /// <summary>Creates a subscription. Fails when the subscription reference is already taken.</summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionDetails details, CancellationToken cancellationToken = default);
}