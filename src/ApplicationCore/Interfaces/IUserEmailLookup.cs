using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IUserEmailLookup
{
    /// <returns>The user's current email address, or null when it isn't known.</returns>
    Task<string?> GetEmailAsync(string userName);
}
