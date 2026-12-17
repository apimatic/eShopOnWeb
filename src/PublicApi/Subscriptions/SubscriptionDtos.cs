namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanDto
{
    public int? Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool? RequireCreditCard { get; set; }
    public bool? Taxable { get; set; }
    public int? ProductPricePointId { get; set; }
}

public sealed class SubscriptionDto
{
    public int? Id { get; set; }
    public string? Reference { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? State { get; set; }
    public System.DateTimeOffset? NextBillingDate { get; set; }
    public System.DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public int? CustomerId { get; set; }
    public int? ProductPricePointId { get; set; }
}

public sealed class SubscriptionPlansResult
{
    public SubscriptionPlansResult(System.Collections.Generic.IReadOnlyList<SubscriptionPlanDto> plans, bool truncated)
    {
        Plans = plans;
        Truncated = truncated;
    }

    public System.Collections.Generic.IReadOnlyList<SubscriptionPlanDto> Plans { get; }
    public bool Truncated { get; }
}

public sealed class MySubscriptionsResult
{
    public MySubscriptionsResult(System.Collections.Generic.IReadOnlyList<SubscriptionDto> subscriptions, bool truncated)
    {
        Subscriptions = subscriptions;
        Truncated = truncated;
    }

    public System.Collections.Generic.IReadOnlyList<SubscriptionDto> Subscriptions { get; }
    public bool Truncated { get; }
}
