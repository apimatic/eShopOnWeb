using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public interface IBillingRecovery
{
    Task RecoverAsync(CancellationToken cancellationToken);
}
