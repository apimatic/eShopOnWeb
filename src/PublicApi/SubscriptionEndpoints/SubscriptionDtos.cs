using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public int ProductId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int PricePointId { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string BillingInterval { get; set; } = string.Empty;
    public bool RequiresPaymentMethod { get; set; }
}

public class SubscriptionDto
{
    public long Id { get; set; }
    public int CustomerId { get; set; }
    public string State { get; set; } = string.Empty;
    public int ProductId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string Currency { get; set; } = string.Empty;
    public string BillingInterval { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? Reference { get; set; }
}

public class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse() { }
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId) { }

    public System.Collections.Generic.List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public class SubscriptionListResponse : BaseResponse
{
    public SubscriptionListResponse() { }
    public SubscriptionListResponse(Guid correlationId) : base(correlationId) { }

    public System.Collections.Generic.List<SubscriptionDto> Subscriptions { get; set; } = new();
}
