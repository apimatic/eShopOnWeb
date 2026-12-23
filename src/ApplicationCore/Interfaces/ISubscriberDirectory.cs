using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriberDirectory
{
    /// <returns>The user as a subscriber, or null when no such user exists.</returns>
    Task<Subscriber?> FindAsync(string userName);
}
