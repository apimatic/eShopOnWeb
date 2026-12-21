using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thin transport layer over the Maxio Billing API. Pure I/O: no orchestration,
/// no idempotency policy. Failures surface as
/// <see cref="ApplicationCore.Exceptions.BillingApiException"/> carrying the
/// upstream status code.
/// </summary>
public interface IMaxioBillingApi
{
    /// <summary>
    /// Looks up a customer by their unique application reference.
    /// Returns null when no customer has that reference (upstream 404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. The reference must be unique on the site.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the products (plans) in a product family, addressed by handle.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for an existing customer. A deterministic
    /// <paramref name="uniquenessToken"/> makes concurrent retries safe:
    /// Maxio rejects a repeated token within 60 minutes with 409.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, string? uniquenessToken, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}