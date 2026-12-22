using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan (Maxio product) offered by the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }
    public string? Handle { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>Recurring price in cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring price formatted for display, e.g. "$299.00".</summary>
    public string Price { get; set; } = string.Empty;

    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>One-time setup fee in cents, when any.</summary>
    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }

    public bool Taxable { get; set; }

    /// <summary>Whether a payment method is required at signup.</summary>
    public bool RequireCreditCard { get; set; }

    public string? ProductFamilyHandle { get; set; }

    internal static string FormatPrice(long priceInCents) =>
        (priceInCents / 100m).ToString("$#,##0.00", CultureInfo.InvariantCulture);
}