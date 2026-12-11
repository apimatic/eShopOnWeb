using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>False when the plan walk was cut short by a cap or deadline.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents / 100m;
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan; defaults to the standard Pro plan when omitted.</summary>
    public string? PlanHandle { get; set; }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public CreateSubscriptionResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsRequest : BaseRequest { }

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public int Count => Subscriptions.Count;
    /// <summary>The provider operation exposes no paging, so this is always true.</summary>
    public bool IsComplete { get; set; } = true;
}
