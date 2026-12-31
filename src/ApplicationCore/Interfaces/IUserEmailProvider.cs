using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IUserEmailProvider
{
    /// <summary>Returns the user's email address, or null if the user or the address is unknown.</summary>
    Task<string?> GetEmailAsync(string userName);
}
