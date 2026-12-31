using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IUserEmailProvider
{
    /// <summary>Returns the user's email address, or null when it is not known.</summary>
    Task<string?> GetEmailAsync(string userName);
}
