using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IMaxioBillingClient
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<SubscriptionPlan?> GetPlanByHandleAsync(string handle, CancellationToken cancellationToken = default);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);
    Task<MaxioCustomer> CreateCustomerAsync(SubscriberProfile profile, string uniquenessToken, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BillingSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);
    Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string uniquenessToken, CancellationToken cancellationToken = default);
}
