using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>JSON body of <c>POST /api/subscriptions</c>.</summary>
public class SubscribeRequestBody
{
    /// <summary>Handle of the plan to subscribe to, as listed by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public SubscribeRequest(ShopperIdentity shopper, string? planHandle, CancellationToken cancellationToken)
    {
        Shopper = shopper;
        PlanHandle = planHandle;
        CancellationToken = cancellationToken;
    }

    public ShopperIdentity Shopper { get; }
    public string? PlanHandle { get; }
    public CancellationToken CancellationToken { get; }
}
