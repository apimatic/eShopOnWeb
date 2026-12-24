using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanListResult> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionEnrollmentResult> SubscribeAsync(
        BillingUserContext user,
        string planHandle,
        CancellationToken cancellationToken = default);

    Task<CustomerSubscriptionListResult> GetMySubscriptionsAsync(
        BillingUserContext user,
        CancellationToken cancellationToken = default);
}