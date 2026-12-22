using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Typed client for the Maxio Advanced Billing API.
/// Every method maps 1:1 to an operation in the OpenAPI specification (maxio-spec/maxio/openapi.yaml),
/// which is the authoritative contract for endpoints, auth, schemas, and error models.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>
    /// GET /products.json (operationId: listProducts). Pages through the full catalog.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /customers/lookup.json?reference=... (operationId: readCustomerByReference).
    /// Returns null when no customer exists for the reference (HTTP 404).
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /customers.json (operationId: createCustomer). The reference must be unique;
    /// a duplicate reference fails with 422.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /subscriptions.json (operationId: createSubscription).
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /customers/{customer_id}/subscriptions.json (operationId: listCustomerSubscriptions).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}