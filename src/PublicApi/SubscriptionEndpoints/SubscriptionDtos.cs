using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>True only if the plan walk stopped at its own page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }

    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

/// <summary>Subscribe request: the handle of one of the offered plans.</summary>
public class CreateSubscriptionRequest : CallerRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : CallerRequest
{
    public string? PlanHandle { get; set; }
}

public abstract class CallerRequest : BaseRequest
{
    [System.Text.Json.Serialization.JsonIgnore]
    public SubscriptionCaller? Caller { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Threading.CancellationToken CancellationToken { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int SubscriptionId { get; set; }
}

public class CancelSubscriptionRequest : CallerRequest { }

public class ListMySubscriptionsRequest : CallerRequest { }

public class ListSubscriptionPlansRequest : CallerRequest { }
