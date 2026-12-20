using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A purchasable subscription plan, projected from the Maxio product catalog.</summary>
public sealed class SubscriptionPlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? BillingInterval { get; set; }
}

/// <summary>A Maxio subscription as seen by the subscribed shopper.</summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public int PlanId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public sealed class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse() { }
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public sealed class SubscriptionCreateRequest : BaseRequest
{
    /// <summary>Stable handle of the plan to subscribe to (see GET /api/subscription-plans).</summary>
    public string ProductHandle { get; set; } = string.Empty;
}

public sealed class SubscriptionCreateResponse : BaseResponse
{
    public SubscriptionCreateResponse() { }
    public SubscriptionCreateResponse(Guid correlationId) : base(correlationId) { }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when a new subscription was created; false when an existing one was returned.</summary>
    public bool Created { get; set; }
}

public sealed class MySubscriptionListResponse : BaseResponse
{
    public MySubscriptionListResponse() { }
    public MySubscriptionListResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
