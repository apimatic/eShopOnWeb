using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Looks up the shopper behind an authenticated user name.</summary>
public interface ISubscriberDirectory
{
    Task<Subscriber?> FindByUserNameAsync(string userName, CancellationToken cancellationToken);
}
