using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionUserAccessor
{
    Task<SubscriptionUser> GetCurrentUserAsync(CancellationToken cancellationToken);
}
