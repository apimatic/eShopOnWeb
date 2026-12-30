using System.Linq;
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan walk hit its page cap; the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto Subscription { get; set; } = new();
}

public class ListSubscriptionsResponse : BaseResponse
{
    public ListSubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public int Count => Subscriptions.Count;
}

/// <summary>Body of subscribe / switch. The plan handle must be one of GET /api/subscription-plans.</summary>
public class PlanHandleRequest
{
    [JsonPropertyName("planHandle")] public string? PlanHandle { get; set; }
    // Accepted aliases
    [JsonPropertyName("handle")] public string? Handle { get; set; }
    [JsonPropertyName("productHandle")] public string? ProductHandle { get; set; }
    [JsonPropertyName("newPlanHandle")] public string? NewPlanHandle { get; set; }

    public string? Resolve() => new[] { PlanHandle, NewPlanHandle, ProductHandle, Handle }
        .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();
}
