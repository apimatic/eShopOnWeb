using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ICurrentUserResolver
{
    Task<BillingCustomer?> ResolveAsync(CancellationToken cancellationToken = default);
}
