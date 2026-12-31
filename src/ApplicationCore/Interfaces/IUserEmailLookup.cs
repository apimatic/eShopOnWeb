using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IUserEmailLookup
{
    /// <summary>Returns the email on the user's account, or null if there is none.</summary>
    Task<string?> FindEmailAsync(string userName);
}
