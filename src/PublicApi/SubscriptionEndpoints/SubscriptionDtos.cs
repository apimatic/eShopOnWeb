using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    /// <summary>Price per interval, in the site currency units (not cents).</summary>
    public decimal Price { get; set; }
    public int? IntervalCount { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>True only if the plan list was cut short by the paging safety cap.</summary>
    public bool Truncated { get; set; }
    /// <summary>Plan used by POST /api/subscriptions when planHandle is omitted (if configured).</summary>
    public string? DefaultPlanHandle { get; set; }
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans. Optional when a default plan is configured.</summary>
    public string? PlanHandle { get; set; }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public CreateSubscriptionResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

internal static class SubscriptionMapping
{
    public static SubscriptionDto ToDto(Microsoft.eShopWeb.ApplicationCore.Interfaces.SubscriptionInfo s) => new()
    {
        SubscriptionId = s.SubscriptionId,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        Price = s.Price,
        State = s.State,
        NextBillingDate = s.NextBillingDate
    };
}
