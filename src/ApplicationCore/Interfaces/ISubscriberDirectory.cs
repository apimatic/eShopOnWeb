using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriberDirectory
{
    /// <summary>Returns the user with the given name, or null when there is no such user.</summary>
    Task<Subscriber?> FindAsync(string userName);
}
