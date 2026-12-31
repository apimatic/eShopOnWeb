using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IShopperContactService
{
    /// <summary>
    /// The email address of the signed-in shopper, or null when none is known.
    /// </summary>
    Task<string?> GetEmailAsync(string userName, CancellationToken cancellationToken);
}
