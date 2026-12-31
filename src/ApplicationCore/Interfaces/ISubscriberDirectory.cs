using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriberDirectory
{
    /// <returns>The user, or null when no such account exists (any more).</returns>
    Task<Subscriber?> FindAsync(string userName);
}
