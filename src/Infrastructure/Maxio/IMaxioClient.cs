using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Transport-level client for the Maxio Advanced Billing REST API.
/// Implementations are responsible for authentication, base-address resolution,
/// JSON (de)serialization, and error translation; business orchestration lives
/// in <see cref="MaxioSubscriptionService"/>.
/// </summary>
public interface IMaxioClient
{
    /// <summary>
    /// Finds a (non-archived) product family by its stable API handle, or null
    /// when no such family exists on the site.
    /// </summary>
    Task<MaxioProductFamily?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the non-archived plans (products) belonging to a product family.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListPlansAsync(long productFamilyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a customer by the unique reference supplied by this application
    /// (GET /customers/lookup.json?reference=...). Returns null when no customer
    /// with that reference exists.
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer (POST /customers.json).
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to a customer
    /// (GET /customers/{id}/subscriptions.json).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription (POST /subscriptions.json).
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionRequest request, CancellationToken cancellationToken = default);
}