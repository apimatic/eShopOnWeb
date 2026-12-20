using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
}

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public string State { get; set; } = string.Empty;

    /// <summary>
    /// The end of the current recurring period, i.e. the next regularly scheduled
    /// charge. Falls back to next_assessment_at when the provider omits it.
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? NextAssessmentAt { get; set; }
}

public sealed class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionPlanListResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>True when the bounded page walk stopped before the catalog ended.</summary>
    public bool Truncated { get; set; }
}

public sealed class SubscriptionDetailResponse : BaseResponse
{
    public SubscriptionDetailResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDetailResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();
    public bool AlreadySubscribed { get; set; }
}

public sealed class MySubscriptionListResponse : BaseResponse
{
    public MySubscriptionListResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionListResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();

    /// <summary>True when the bounded page walk stopped before the list ended.</summary>
    public bool Truncated { get; set; }
}
