using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriberDirectory
{
    /// <returns>The user's billing identity, or null when the user does not exist (any more).</returns>
    Task<Subscriber?> FindAsync(string userName);
}
