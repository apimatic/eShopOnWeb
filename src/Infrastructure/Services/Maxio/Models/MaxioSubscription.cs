using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// Subscription (spec: components/schemas/Subscription.yaml).
/// </summary>
public class MaxioSubscription
{
    public long Id { get; set; }

    /// <summary>See spec Subscription-State.yaml (active, trialing, past_due, canceled, ...).</summary>
    public string? State { get; set; }

    public long BalanceInCents { get; set; }

    public long? ProductPriceInCents { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>When the next payment capture will be tried — the next billing date.</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? TrialStartedAt { get; set; }

    public DateTimeOffset? TrialEndedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public bool? CancelAtEndOfPeriod { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    public string? PaymentCollectionMethod { get; set; }

    public MaxioCustomer? Customer { get; set; }

    public MaxioProduct? Product { get; set; }
}