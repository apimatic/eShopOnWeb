using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IShopperDirectory
{
    /// <summary>The shopper's email address, or null when none is known.</summary>
    Task<string?> FindEmailAsync(string userName);
}
