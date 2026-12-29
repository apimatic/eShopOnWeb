using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Recurring-subscription billing; the billing system of record is external.</summary>
public interface ISubscriptionService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionSummary> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken ct);
    Task<SubscriptionList> ListMineAsync(Subscriber subscriber, CancellationToken ct);
    Task<SubscriptionSummary> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionSummary> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct);
}
