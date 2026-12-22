using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The subset of the Maxio Advanced Billing API used by the subscription integration.
/// Endpoint paths, payload shapes and error semantics were verified against the live API
/// and https://developers.maxio.com.
/// </summary>
public interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProductFamilyModel>> GetProductFamiliesAsync(CancellationToken cancellationToken = default);

    Task<MaxioProductFamilyModel?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MaxioProductModel>> GetFamilyProductsAsync(int productFamilyId, CancellationToken cancellationToken = default);

    /// <summary>GET /customers/lookup.json?reference=... — returns null when no customer has that reference (404).</summary>
    Task<MaxioCustomerModel?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>POST /customers.json. A duplicate <c>reference</c> (422) is resolved by returning the existing customer.</summary>
    Task<MaxioCustomerModel> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default);

    /// <summary>GET /subscriptions/lookup.json?reference=... — returns null when no subscription has that reference (404).</summary>
    Task<MaxioSubscriptionModel?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /subscriptions.json with invoice (remittance) collection, so no card is captured at signup.
    /// A duplicate <c>reference</c> (422) is resolved by returning the existing subscription.
    /// </summary>
    Task<MaxioSubscriptionModel> CreateSubscriptionAsync(string customerReference, string productHandle, string reference, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MaxioSubscriptionModel>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);
}