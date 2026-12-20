using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A plan offered by the configured Maxio product family.</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public int PricePointId { get; set; }
    public string PricePointHandle { get; set; } = string.Empty;
    public string PricePointType { get; set; } = string.Empty;
    public long InitialChargeInCents { get; set; }
    public bool HasTrial { get; set; }
    public bool RequiresPaymentMethod { get; set; }
    public bool Taxable { get; set; }
    public bool NeverExpires { get; set; }
}

/// <summary>The user-facing view of a Maxio subscription.</summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int PricePointId { get; set; }
    public string PricePointType { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public int CustomerId { get; set; }
}

public sealed class PlanCatalogResult
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public sealed class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>True when the bounded Maxio paged read stopped before all plans were seen.</summary>
    public bool Truncated { get; set; }
}

public sealed class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}

public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }

    public SubscriptionDto? Subscription { get; set; }
}

public sealed class MySubscriptionsListResponse : BaseResponse
{
    public MySubscriptionsListResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    /// <summary>True when the bounded Maxio paged read stopped before all subscriptions were seen.</summary>
    public bool Truncated { get; set; }
}
