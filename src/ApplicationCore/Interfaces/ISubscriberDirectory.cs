using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Resolves an authenticated user name to the account details subscription billing needs.
/// </summary>
public interface ISubscriberDirectory
{
    /// <summary>
    /// Returns the subscriber for <paramref name="userName"/>, or null when no such account exists.
    /// The lookup is case-insensitive; the result always carries the canonical buyer id.
    /// </summary>
    Task<Subscriber?> FindByUserNameAsync(string userName);
}
