using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Low-level contract against the Maxio Advanced Billing API for the resources this app needs:
/// product-family plans, customers and subscriptions. Implementations handle Maxio-specific
/// concerns (base URL resolution, authentication, error mapping). Orchestration rules such as
/// idempotency live in <see cref="ISubscriptionBillingService"/>.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>Lists the subscribable plans (products) of the configured product family.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Looks up a customer by its unique reference value. Returns null when not found.</summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a customer with the given reference exists, creating it when necessary.
    /// Safe to call concurrently/repeatedly: a duplicate-reference conflict is resolved by
    /// reading the existing customer back.
    /// </summary>
    Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, string firstName, string lastName,
        CancellationToken cancellationToken = default);

    /// <summary>Lists all subscriptions belonging to a customer.</summary>
    Task<IReadOnlyList<CustomerSubscription>> GetCustomerSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription for an existing customer on the given plan.
    /// Throws <see cref="SubscriptionAlreadyExistsException"/> when the reference (or uniqueness
    /// token) was already used, and <see cref="MaxioUpstreamException"/> for other API errors.
    /// </summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a subscription by its reference value. Throws <see cref="SubscriptionNotFoundException"/>
    /// when it does not exist.
    /// </summary>
    Task<CustomerSubscription> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);
}