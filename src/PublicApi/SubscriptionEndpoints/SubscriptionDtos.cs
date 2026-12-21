using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public bool RequiresPaymentMethod { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        Price = plan.Price,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        RequiresPaymentMethod = plan.RequiresPaymentMethod
    };
}

public sealed class SubscriptionDto
{
    public long Id { get; set; }
    public long MaxioCustomerId { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public static SubscriptionDto From(SubscriptionDetails details) => new()
    {
        Id = details.MaxioSubscriptionId,
        MaxioCustomerId = details.MaxioCustomerId,
        Reference = details.SubscriptionReference,
        PlanHandle = details.PlanHandle,
        PlanName = details.PlanName,
        Price = details.Price,
        State = details.State,
        NextBillingAt = details.NextBillingAt,
        CurrentPeriodEndsAt = details.CurrentPeriodEndsAt
    };
}

public sealed class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The stable API handle of a plan returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}

public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public CreateSubscriptionResponse() { }

    /// <summary>True when a new Maxio subscription was created; false for an idempotent replay.</summary>
    public bool Created { get; set; }
    public string Message { get; set; } = string.Empty;
    public SubscriptionDto? Subscription { get; set; }
}

public sealed class SubscriptionPlanListRequest : BaseRequest
{
}

public sealed class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionPlanListResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public sealed class MySubscriptionListRequest : BaseRequest
{
}

public sealed class MySubscriptionListResponse : BaseResponse
{
    public MySubscriptionListResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionListResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
