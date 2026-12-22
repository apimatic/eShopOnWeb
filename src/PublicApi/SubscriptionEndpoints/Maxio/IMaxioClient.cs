using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

/// <summary>
/// Typed client for the subset of the Maxio (Chargify Advanced Billing) API
/// needed by the eShopOnWeb subscription capability.
/// </summary>
public interface IMaxioClient
{
    /// <summary>Lists the non-archived products ("plans") of the configured product family.</summary>
    Task<IReadOnlyList<MaxioPlan>> GetProductFamilyPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a customer by their reference (the eShopOnWeb user id).
    /// Returns <c>null</c> when no customer with that reference exists.
    /// </summary>
    Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. If a customer with the same reference was created
    /// concurrently, the existing customer is returned instead of failing.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrolls an existing customer in a product (plan). No payment method is
    /// supplied: the request asks Maxio to enroll the customer on an invoiced
    /// (remittance) basis and falls back to other collection methods if the
    /// site does not accept them.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, long customerId, CancellationToken cancellationToken = default);

    /// <summary>Lists all subscriptions belonging to a customer.</summary>
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}