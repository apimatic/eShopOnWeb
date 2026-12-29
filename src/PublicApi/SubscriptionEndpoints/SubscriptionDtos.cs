using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequestBody
{
    /// <summary>Handle of the plan to subscribe to (must be one returned by GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }
    public string? NewPlanHandle { get; set; }

    public string? Resolve() => FirstNonBlank(PlanHandle, NewPlanHandle, ProductHandle, Handle);

    private static string? FirstNonBlank(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v!.Trim();
        return null;
    }
}

public class SubscriptionPlansResponse : BaseResponse
{
    public SubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<PlanInfo> Plans { get; set; } = new List<PlanInfo>();
    /// <summary>True when the plan list could not be read completely.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId, SubscriptionInfo subscription) : base(correlationId)
    {
        Subscription = subscription;
    }
    public SubscriptionInfo Subscription { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<SubscriptionInfo> Subscriptions { get; set; } = new List<SubscriptionInfo>();
}
