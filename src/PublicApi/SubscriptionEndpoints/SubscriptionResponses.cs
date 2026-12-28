using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<PlanDto> Plans { get; set; } = new();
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

/// <summary>Carries the caller identity (from the JWT) and abort token next to the body; neither is read from the body.</summary>
public abstract class SubscriptionCallRequest : BaseRequest
{
    [JsonIgnore] public string UserName { get; set; } = "";
    [JsonIgnore] public CancellationToken Ct { get; set; }
}

public class ListSubscriptionPlansRequest : SubscriptionCallRequest { }

public class SubscribeRequest : SubscriptionCallRequest
{
    public string PlanHandle { get; set; } = "";
}

public class ListMySubscriptionsRequest : SubscriptionCallRequest { }

public class SwitchSubscriptionPlanRequest : SubscriptionCallRequest
{
    [JsonIgnore] public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = "";
}

public class CancelSubscriptionRequest : SubscriptionCallRequest
{
    [JsonIgnore] public int SubscriptionId { get; set; }
}
