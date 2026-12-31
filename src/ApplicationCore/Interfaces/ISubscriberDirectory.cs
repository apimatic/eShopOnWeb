using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriberDirectory
{
    /// <summary>Returns null when no such user exists (e.g. a token that outlived its account).</summary>
    Task<Subscriber?> FindByUserNameAsync(string userName);
}
