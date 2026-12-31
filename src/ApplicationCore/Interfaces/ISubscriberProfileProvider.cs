using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriberProfileProvider
{
    /// <returns>Null when no eShop user has that name.</returns>
    Task<SubscriberProfile?> FindAsync(string userName, CancellationToken cancellationToken = default);
}
