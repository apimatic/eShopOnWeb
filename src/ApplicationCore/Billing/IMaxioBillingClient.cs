using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Client for the Maxio Advanced Billing API operations needed by the subscription flow.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Finds a customer by their unique application reference.
    /// Returns null when no customer with the reference exists.
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a customer exists for the given reference, creating it when missing.
    /// Idempotent: concurrent or repeated calls never create duplicate customers.
    /// </summary>
    Task<MaxioCustomer> EnsureCustomerAsync(
        string reference,
        string firstName,
        string lastName,
        string email,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the subscribable plans (products) in the configured product family.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscriptionPlan>> ListSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription of a customer to a product (plan).
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(
        string customerReference,
        string productHandle,
        CancellationToken cancellationToken = default);
}