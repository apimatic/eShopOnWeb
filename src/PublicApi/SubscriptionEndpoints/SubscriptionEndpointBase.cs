using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelper
{
    /// <summary>The caller's identity always comes from the validated JWT, never from the request body.</summary>
    public static string UserName(HttpContext ctx)
    {
        var name = ctx.User.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name)) throw new SubscriptionException(401, "Unauthenticated.");
        return name;
    }
}

public class SubscriptionPlansResponse : BaseResponse
{
    public SubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionPlansResponse() { }
    public System.Collections.Generic.IReadOnlyList<PlanDto> Plans { get; set; } = System.Array.Empty<PlanDto>();
    /// <summary>True when the catalog was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }
    public System.Collections.Generic.IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = System.Array.Empty<SubscriptionDto>();
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to. Optional when a default plan is configured.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to.</summary>
    public string? PlanHandle { get; set; }
}
