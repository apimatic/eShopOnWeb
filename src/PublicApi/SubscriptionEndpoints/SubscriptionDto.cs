using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string State { get; set; } = string.Empty;
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
    public long? PriceInCents { get; set; }
    public string? FormattedPrice { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>
    /// When the next renewal charge is scheduled (Maxio current_period_ends_at).
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    /// <summary>
    /// When Maxio will next attempt/assess payment (may differ from NextBillingDate while a
    /// payment is being retried).
    /// </summary>
    public DateTimeOffset? NextAssessmentDate { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public long BalanceInCents { get; set; }
}