using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan, as returned by the plan list.</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>A request body together with the shopper the token identifies.</summary>
public record SubscribeCommand(Shopper Shopper, CreateSubscriptionRequest Request);
