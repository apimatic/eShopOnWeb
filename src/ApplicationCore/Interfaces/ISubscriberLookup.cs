using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriberLookup
{
    Task<Subscriber?> FindByUserNameAsync(string userName);
}
