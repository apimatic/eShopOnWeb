using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thin typed client over the Maxio Billing API. All members map to documented
/// endpoints and never embed site-specific identifiers.
/// </summary>
public interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProductWire>> ListProductsAsync(CancellationToken cancellationToken);

    Task<MaxioCustomerWire?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioCustomerWire> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken);

    Task<MaxioSubscriptionWire?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioSubscriptionWire>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<MaxioSubscriptionWire> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken);
}
