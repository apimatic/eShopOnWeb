using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IUserEmailLookup
{
    Task<string?> GetEmailAsync(string userName);
}
