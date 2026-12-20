using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Thin boundary over the Maxio Advanced Billing API. All methods use the .json endpoints
/// and throw <see cref="MaxioApiException"/> (or <see cref="MaxioDuplicateSubmissionException"/>)
/// for upstream failures. Lookup methods return null on 404.
/// </summary>
public interface IMaxioBillingClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default);

    Task<long?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    Task<long> CreateCustomerAsync(string reference, string email, string firstName, string lastName, string uniquenessToken, CancellationToken cancellationToken = default);

    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, string uniquenessToken, CancellationToken cancellationToken = default);

    Task<MaxioSubscription?> GetSubscriptionAsync(long subscriptionId, CancellationToken cancellationToken = default);
}
