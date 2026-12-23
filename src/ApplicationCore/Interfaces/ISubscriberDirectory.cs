using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriberDirectory
{
    /// <returns>Null when no such user exists, e.g. a token that outlived its account.</returns>
    Task<Subscriber?> FindAsync(string? userName);
}
