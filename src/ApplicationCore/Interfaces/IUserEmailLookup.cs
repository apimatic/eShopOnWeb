using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IUserEmailLookup
{
    /// <summary>Returns the email address on the user's account, or null when there is none.</summary>
    Task<string?> GetEmailAsync(string userName);
}
