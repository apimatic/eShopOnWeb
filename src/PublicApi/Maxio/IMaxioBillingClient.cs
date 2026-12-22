using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Low-level client for the Maxio (Chargify) Billing API, scoped to the operations
/// eShopOnWeb subscription billing needs:
/// list plans, find/create customers (idempotently, by reference), and create/list subscriptions.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Lists the products (plans) of a product family. The family can be specified by
    /// numeric id or as "handle:{handle}".
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a customer by their unique reference value. Returns null when no customer matches.
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. The reference value must be unique per site; a duplicate
    /// reference is rejected by the API (409/422) and surfaced as a <see cref="MaxioApiException"/>.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for a customer and product (plan).
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, CancellationToken cancellationToken = default);
}