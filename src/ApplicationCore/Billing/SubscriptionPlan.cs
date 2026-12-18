using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class SubscriptionPlan
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public bool RequiresPaymentMethod { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string ProductFamilyName { get; set; } = string.Empty;
    public bool Archived { get; set; }

    public decimal Price => PriceInCents / 100m;
}
