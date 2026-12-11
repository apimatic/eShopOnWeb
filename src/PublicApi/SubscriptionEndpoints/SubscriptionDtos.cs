using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    /// <summary>False when the plan needs a payment method, which this API does not collect.</summary>
    public bool Subscribable { get; set; }
}

public class SubscriptionDto
{
    public string PlanHandle { get; set; } = string.Empty;
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents / 100m;
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public int? SubscriptionId { get; set; }
    /// <summary>False when the billing system could not be read for this row right now.</summary>
    public bool Available { get; set; } = true;
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>False when the walk of the plan list stopped at its page cap: the list may be partial.</summary>
    public bool IsComplete { get; set; } = true;
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of one of the plans returned by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }

    /// <summary>created | existing | pending</summary>
    public string Status { get; set; } = string.Empty;
    public string? Message { get; set; }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }

    public int Count => Subscriptions.Count;
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
