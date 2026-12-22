using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Maxio;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Low-level transport for the Maxio Billing API endpoints used by the subscription flow.
/// Implementations are responsible for authentication, pagination, and translating Maxio
/// error responses (404/409/422/429) into <see cref="MaxioApiException"/>.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Lists the non-archived products (plans) of the given product family, including the
    /// site currency on each plan.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscriptionPlan>> GetSubscriptionPlansAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a customer by their unique reference, or returns null when none exists.
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. Throws <see cref="MaxioDuplicateSubmissionException"/> (409) when
    /// the uniqueness token was already used, and <see cref="MaxioApiException"/> (422) when
    /// the reference is already taken by another customer.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerInfo customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for an existing customer and product. The uniqueness token
    /// guards against duplicate submissions within Maxio's 60-minute deduplication window.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, long customerId, string uniquenessToken, CancellationToken cancellationToken = default);
}