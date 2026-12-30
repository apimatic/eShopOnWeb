using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>JSON body of <c>POST /api/subscriptions/{subscriptionId}/switch</c>.</summary>
public class SwitchSubscriptionPlanRequestBody
{
    /// <summary>Handle of the plan to move the subscription to, as listed by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    public SwitchSubscriptionPlanRequest(ShopperIdentity shopper, int subscriptionId, string? planHandle, CancellationToken cancellationToken)
    {
        Shopper = shopper;
        SubscriptionId = subscriptionId;
        PlanHandle = planHandle;
        CancellationToken = cancellationToken;
    }

    public ShopperIdentity Shopper { get; }
    public int SubscriptionId { get; }
    public string? PlanHandle { get; }
    public CancellationToken CancellationToken { get; }
}
