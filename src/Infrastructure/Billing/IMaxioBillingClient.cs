using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal interface IMaxioBillingClient
{
    Task<IReadOnlyList<ProductFamilyDto>> GetProductFamiliesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ProductDto>> GetProductsForFamilyAsync(int productFamilyId, CancellationToken cancellationToken);
    Task<ProductDto?> GetProductByHandleAsync(string handle, CancellationToken cancellationToken);
    Task<CustomerDto?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<CustomerDto> CreateCustomerAsync(CreateCustomerBody customer, CancellationToken cancellationToken);
    Task<SubscriptionDto?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<SubscriptionDto> CreateSubscriptionAsync(CreateSubscriptionBody subscription, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}
