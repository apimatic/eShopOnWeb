using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer's subscription to a plan in Maxio.
/// </summary>
public class CustomerSubscription
{
    public long Id { get; init; }

    /// <summary>Maxio subscription state, e.g. "active", "trial", "canceled", "expired".</summary>
    public string State { get; init; } = string.Empty;

    /// <summary>Our application reference value for the subscription (unique per user + plan).</summary>
    public string? Reference { get; init; }

    public long CustomerId { get; init; }

    public long? PlanId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public int? PriceInCents { get; init; }
    public string? Currency { get; init; }

    /// <summary>Next billing (assessment) date, from Maxio's next_assessment_at.</summary>
    public DateTimeOffset? NextBillingDate { get; init; }

    public DateTimeOffset? CurrentPeriodStart { get; init; }
    public DateTimeOffset? CurrentPeriodEnd { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public string? PaymentCollectionMethod { get; init; }
}