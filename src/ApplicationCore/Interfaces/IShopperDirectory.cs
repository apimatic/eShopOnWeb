using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IShopperDirectory
{
    /// <returns>The registered user, or null when the account no longer exists.</returns>
    Task<Shopper?> FindAsync(string userName);
}
