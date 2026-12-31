using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriberDirectory
{
    /// <summary>Looks up the user, returning the canonical user name; null when there is no such user.</summary>
    Task<Subscriber?> FindByUserNameAsync(string userName);
}
