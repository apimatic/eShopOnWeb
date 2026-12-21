using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanDto
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
}

public sealed record SubscriptionDto
{
    public int Id { get; init; }
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; init; }
    public string Reference { get; init; } = string.Empty;
    public int MaxioCustomerId { get; init; }
    /// <summary>True when the state came from the local claim because Maxio could not be refreshed.</summary>
    public bool Stale { get; init; }
}

public sealed class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse() { }
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>True when a page cap stopped the walk before Maxio ran out of plans.</summary>
    public bool Truncated { get; set; }
}

public sealed class SubscribeRequest : BaseRequest
{
    [Required(AllowEmptyStrings = false)]
    public string PlanHandle { get; set; } = string.Empty;
}

public sealed class SubscribeResponse : BaseResponse
{
    public SubscribeResponse() { }
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }

    public SubscriptionDto Subscription { get; set; } = new();
}

public sealed class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse() { }
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
