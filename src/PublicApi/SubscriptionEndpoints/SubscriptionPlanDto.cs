using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan (Maxio product) offered by the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents.HasValue ? PriceInCents.Value / 100m : null;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool? RequireCreditCard { get; set; }
    public bool? Taxable { get; set; }
}

/// <summary>
/// An add-on component (e.g. a metered component) offered by the configured product family.
/// </summary>
public class SubscriptionComponentDto
{
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Kind { get; set; }
    public long? PricePerUnitInCents { get; set; }
    public string? UnitName { get; set; }
}

/// <summary>
/// A subscription as Maxio (the billing system of record) holds it.
/// <see cref="NextBillingAt"/> is when the next regularly scheduled attempted charge occurs.
/// </summary>
public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? State { get; set; }
    public string? Reference { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents.HasValue ? PriceInCents.Value / 100m : null;
    public string? Currency { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }

    public static SubscriptionDto From(ApplicationCore.MaxioSubscriptionInfo info) => new()
    {
        Id = info.Id,
        State = info.State,
        Reference = info.Reference,
        PlanHandle = info.PlanHandle,
        PlanName = info.PlanName,
        PriceInCents = info.PriceInCents,
        Currency = info.Currency,
        NextBillingAt = info.NextBillingAt,
        NextAssessmentAt = info.NextAssessmentAt,
        CreatedAt = info.CreatedAt,
        ActivatedAt = info.ActivatedAt,
    };
}