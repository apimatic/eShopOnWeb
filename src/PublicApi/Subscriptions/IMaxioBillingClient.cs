using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Thin, typed client for the Maxio Billing API. All calls are made server-side;
/// the API key is never exposed to browsers.
/// </summary>
public interface IMaxioBillingClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken);

    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioCustomer> CreateCustomerAsync(
        string reference,
        string email,
        string uniquenessToken,
        CancellationToken cancellationToken);

    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioSubscription> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string reference,
        string paymentCollectionMethod,
        string uniquenessToken,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken);

    Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken);
}
