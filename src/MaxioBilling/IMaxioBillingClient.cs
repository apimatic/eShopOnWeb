using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.MaxioBilling.Models;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// Thin client over the Maxio Advanced Billing HTTP API for the capabilities the
/// eShopOnWeb subscription flow needs: catalog (plans), customers, subscriptions.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// Lists the non-archived plans (products) in the configured product family.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a single product by its handle. Returns null when no product with that
    /// handle exists.
    /// </summary>
    Task<MaxioProduct?> GetPlanByHandleAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a customer by their unique reference. Returns null when not found (HTTP 404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. The reference must be unique site-wide; a duplicate reference
    /// is rejected by Maxio with HTTP 422.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerToCreate customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a subscription by its reference. Returns null when not found (HTTP 404).
    /// </summary>
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription. A <paramref name="uniquenessToken"/> is sent with the request
    /// so that a retry of the same request is rejected by Maxio (HTTP 409) instead of
    /// creating a duplicate.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionToCreate subscription, string uniquenessToken, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer (paginated internally).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}