using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IShopperEmailLookup
{
    /// <summary>The email on the shopper's account, or null when there is none.</summary>
    Task<string?> FindEmailAsync(string userName);
}
