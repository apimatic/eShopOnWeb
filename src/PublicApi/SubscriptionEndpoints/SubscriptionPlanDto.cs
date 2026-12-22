using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan offered by the configured Maxio product family.
/// </summary>
public class SubscriptionPlanDto
{
    public string? Handle { get; set; }

    public string? Name { get; set; }

    public long? PriceInCents { get; set; }

    public int? Interval { get; set; }

    /// <summary>Raw Maxio interval unit wire value ("day" or "month").</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Human-readable price, e.g. "$299.00 per month".</summary>
    public string? FormattedPrice { get; set; }

    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }

    public bool? RequireCreditCard { get; set; }

    public bool? Taxable { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }
}