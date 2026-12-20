using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? PricePointHandle { get; set; }
    public int? PricePointId { get; set; }
}

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal? Price { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public int? PricePointId { get; set; }
}

public sealed class SubscribeRequest : BaseRequest
{
    [Required]
    public string PlanHandle { get; set; } = string.Empty;
}

public sealed class ListSubscriptionPlansRequest : BaseRequest { }

public sealed class MySubscriptionsRequest : BaseRequest { }
