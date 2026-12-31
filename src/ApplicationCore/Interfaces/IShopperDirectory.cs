using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IShopperDirectory
{
    /// <returns>The user as stored, or null when there is no such user.</returns>
    Task<Shopper?> FindByUserNameAsync(string userName);
}
