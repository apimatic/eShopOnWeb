using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class UserRequest : BaseRequest
{
    /// <summary>Caller identity from the JWT; never bound from the body.</summary>
    [JsonIgnore]
    public string? UserName { get; set; }
}

public class SubscribeRequest : UserRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : UserRequest
{
    [JsonIgnore]
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    // accepted aliases for the new plan's handle
    public string? NewPlanHandle { get; set; }
    public string? ProductHandle { get; set; }

    public string? ResolvedPlanHandle =>
        FirstNonBlank(PlanHandle, NewPlanHandle, ProductHandle);

    private static string? FirstNonBlank(params string?[] v) => System.Array.Find(v, s => !string.IsNullOrWhiteSpace(s));
}

public class CancelSubscriptionRequest : UserRequest
{
    public int SubscriptionId { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short; plans may be missing.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
