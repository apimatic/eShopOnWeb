using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public interface IUserAccountLookup
{
    Task<SubscriberProfile?> FindByUserNameAsync(string userName, CancellationToken cancellationToken = default);
}
