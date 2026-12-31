using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public long Id { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public string? Currency { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>Billing system state, e.g. active, past_due or canceled.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Null when no further billing is scheduled.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }

    /// <summary>"remittance" means the shopper is invoiced rather than charged automatically.</summary>
    public string? PaymentCollectionMethod { get; set; }
    public decimal BalanceDue { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}
