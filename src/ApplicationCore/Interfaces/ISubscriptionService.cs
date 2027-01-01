using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Recurring-subscription billing; the billing system is the system of record.</summary>
public interface ISubscriptionService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionSummary> SubscribeAsync(SubscriptionCaller caller, string planHandle, CancellationToken ct);
    Task<SubscriptionSummaryList> ListMineAsync(SubscriptionCaller caller, CancellationToken ct);
    Task<SubscriptionSummary> SwitchPlanAsync(SubscriptionCaller caller, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionSummary> CancelAsync(SubscriptionCaller caller, int subscriptionId, CancellationToken ct);
}
