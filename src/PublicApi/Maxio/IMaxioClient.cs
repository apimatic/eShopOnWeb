using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Typed client for the subset of the Maxio (Advanced Billing) API used by the
/// subscription billing integration. All calls are JSON over HTTPS with Basic-auth.
/// </summary>
public interface IMaxioClient
{
    /// <summary>GET /site.json — site currency code (cached).</summary>
    Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken = default);

    /// <summary>GET /product_families/handle:{handle}/products.json — plans available for subscription.</summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>GET /customers/lookup.json?reference={reference}. Returns null when no customer matches (404).</summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>POST /customers.json. Maxio enforces uniqueness of the customer reference.</summary>
    Task<MaxioCustomer> CreateCustomerAsync(NewMaxioCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>GET /customers/{customerId}/subscriptions.json.</summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>POST /subscriptions.json. Returns 201 with the created subscription.</summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(NewMaxioSubscription subscription, CancellationToken cancellationToken = default);
}