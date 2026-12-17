using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IMaxioBillingService
{
    Task<IReadOnlyList<MaxioPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);
    Task<MaxioSubscribeResult> SubscribeAsync(string customerReference, string email, string productHandle, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MaxioSubscriptionInfo>> GetSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default);
}
