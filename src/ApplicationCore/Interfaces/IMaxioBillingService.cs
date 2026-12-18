using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IMaxioBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<CustomerSubscriptions> GetSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default);
    Task<SubscriptionResult> SubscribeAsync(SubscriptionCustomer customer, string planHandle, CancellationToken cancellationToken = default);
}
