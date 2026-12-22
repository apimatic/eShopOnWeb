using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Typed wrapper over the Maxio Advanced Billing REST API for the operations eShopOnWeb
/// needs: reading the plan catalog (products/components in a product family) and managing
/// customers and subscriptions. All methods are asynchronous and cancellation-aware.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Lists the products (plans) that belong to a product family.
    /// </summary>
    /// <param name="productFamilyIdOrHandle">
    /// The product family id, or its handle prefixed with <c>handle:</c>
    /// (e.g. <c>handle:my-family</c>).
    /// </param>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the components (e.g. metered add-ons) that belong to a product family.
    /// </summary>
    Task<IReadOnlyList<MaxioComponent>> ListComponentsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a customer by their unique <c>reference</c> value.
    /// Returns <c>null</c> when no customer matches (Maxio responds 404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. The <c>reference</c> must be unique per site.
    /// </summary>
    /// <exception cref="MaxioApiException">
    /// Thrown when creation fails; <see cref="MaxioApiException.IsDuplicateReference"/> is true
    /// when the reference is already taken.
    /// </exception>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a subscription by its unique <c>reference</c> value.
    /// Returns <c>null</c> when no subscription matches (Maxio responds 404).
    /// </summary>
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for a customer and product.
    /// </summary>
    /// <exception cref="MaxioApiException">
    /// Thrown when creation fails; see <see cref="MaxioApiException.IsDuplicateReference"/> and
    /// <see cref="MaxioApiException.IsNoPaymentMethodOnFile"/> for common, handled conditions.
    /// </exception>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}