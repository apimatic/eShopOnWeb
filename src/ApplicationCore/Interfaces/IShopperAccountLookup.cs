using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IShopperAccountLookup
{
    Task<ShopperAccount?> FindByUserNameAsync(string userName);
}
