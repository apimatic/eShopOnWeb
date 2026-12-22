using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Typed client for the Maxio Advanced Billing API operations required by the
/// subscription billing integration.
/// </summary>
public interface IMaxioClient
{
    /// <summary>
    /// Finds a non-archived product family by its handle. Returns null when no match exists.
    /// </summary>
    Task<MaxioProductFamily?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the products (subscription plans) that belong to a product family.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(long productFamilyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a customer by the unique application-supplied reference. Returns null when
    /// no customer with the reference exists (Maxio answers 404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. The reference must be unique; creating a second customer with
    /// an existing reference fails with 422.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(string reference, string? firstName, string? lastName, string? email, string? organization, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions that belong to a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for an existing customer (identified by reference) and product
    /// (identified by handle).
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(string customerReference, string productHandle, string paymentCollectionMethod, CancellationToken cancellationToken = default);
}