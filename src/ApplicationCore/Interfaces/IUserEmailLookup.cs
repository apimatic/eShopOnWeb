using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IUserEmailLookup
{
    /// <summary>The email address on the user's account, or the user name (an email in this app) when there is none.</summary>
    Task<string> GetEmailAsync(string userName);
}
