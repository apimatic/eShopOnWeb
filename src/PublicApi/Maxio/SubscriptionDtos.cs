using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class SubscriptionPlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public int PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public int PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public int CustomerId { get; set; }
    public string? CustomerReference { get; set; }
}

public sealed record SubscriptionMutationResult(SubscriptionDto Subscription, bool Created);
