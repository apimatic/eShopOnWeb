using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thin, testable wrapper over the Maxio Advanced Billing HTTP API.
/// </summary>
public interface IMaxioApiClient
{
    Task<MaxioProductFamilyEnvelope> GetProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioProductEnvelope>> ListProductsAsync(long productFamilyId, int page, int perPage, CancellationToken cancellationToken);

    Task<MaxioPricePointListEnvelope> ListPricePointsAsync(long productId, int page, int perPage, CancellationToken cancellationToken);

    Task<MaxioCustomerEnvelope?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioCustomerEnvelope> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken);

    Task<MaxioSubscriptionEnvelope?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioSubscriptionEnvelope> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioSubscriptionEnvelope>> ListCustomerSubscriptionsAsync(long customerId, int page, int perPage, CancellationToken cancellationToken);
}
