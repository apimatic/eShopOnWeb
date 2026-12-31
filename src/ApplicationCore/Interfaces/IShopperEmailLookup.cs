using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IShopperEmailLookup
{
    /// <returns>The email on the shopper's account, or null when there is none.</returns>
    Task<string?> FindEmailAsync(string userName);
}
