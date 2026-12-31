using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IShopperDirectory
{
    Task<Shopper?> FindAsync(string userName);
}
