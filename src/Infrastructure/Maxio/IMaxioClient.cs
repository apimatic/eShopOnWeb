using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio.WireModels;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Thin typed facade over the operations in
/// maxio-spec/maxio/openapi.yaml used by the subscription capability.</summary>
public interface IMaxioClient
{
    Task<Customer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<Customer> CreateCustomerAsync(CreateCustomerBody customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<Product>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken);

    Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<Subscription> CreateSubscriptionAsync(CreateSubscriptionBody subscription, CancellationToken cancellationToken);

    Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}
