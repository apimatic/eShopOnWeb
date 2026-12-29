using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (one returned by GET /api/subscription-plans).</summary>
    public string PlanHandle { get; set; } = "";
}

public class SwitchPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to.</summary>
    public string PlanHandle { get; set; } = "";
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>False only when the plan list was cut short by our own page cap.</summary>
    public bool Complete { get; set; } = true;
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
}

public class ListSubscriptionsResponse : BaseResponse
{
    public ListSubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

internal static class SubscriptionMapping
{
    public static SubscriptionDto ToDto(SubscriptionSummary s) => new()
    {
        SubscriptionId = s.SubscriptionId,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PriceInCents,
        Price = s.Price,
        Interval = s.Interval,
        IntervalUnit = s.IntervalUnit,
        State = s.State,
        NextBillingDate = s.NextBillingDate,
        CanceledAt = s.CanceledAt,
    };
}
