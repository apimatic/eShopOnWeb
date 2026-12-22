using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Typed client for the Maxio (Advanced Billing) REST API operations needed by
/// the subscription billing integration.
/// </summary>
public interface IMaxioClient
{
    /// <summary>
    /// Finds a product family by its handle. Returns null when no family with that handle exists.
    /// </summary>
    Task<MaxioProductFamily?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all (non-archived and archived) products in a product family.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(long productFamilyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a customer by their unique application-supplied reference. Returns null when not found.
    /// </summary>
    Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. Throws <see cref="MaxioApiException"/> (422, IsDuplicateReference)
    /// when another customer already uses the same reference.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a subscription by its unique reference. Note: Maxio ignores the reference filter
    /// when it matches nothing, so this method filters results client-side and returns null
    /// when no subscription with exactly that reference exists.
    /// </summary>
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription. Throws <see cref="MaxioApiException"/> (422, IsDuplicateReference)
    /// when a subscription with the same reference already exists.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default);
}