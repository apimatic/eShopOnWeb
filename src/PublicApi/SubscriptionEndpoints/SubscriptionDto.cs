using System;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A recurring subscription belonging to the authenticated shopper.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Maxio subscription state (e.g. active, trialing, past_due, canceled).</summary>
    public string State { get; set; } = string.Empty;

    public string? ProductHandle { get; set; }

    public string? ProductName { get; set; }

    /// <summary>Recurring price in cents for the subscribed plan version.</summary>
    public long? ProductPriceInCents { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    /// <summary>When the next payment is attempted (next billing date).</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public long? CustomerId { get; set; }

    public static SubscriptionDto From(SubscriptionDetails details) => new()
    {
        Id = details.Id,
        State = details.State,
        ProductHandle = details.ProductHandle,
        ProductName = details.ProductName,
        ProductPriceInCents = details.ProductPriceInCents,
        Interval = details.Interval,
        IntervalUnit = details.IntervalUnit,
        NextBillingDate = details.NextAssessmentAt,
        CurrentPeriodStartedAt = details.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = details.CurrentPeriodEndsAt,
        ActivatedAt = details.ActivatedAt,
        ExpiresAt = details.ExpiresAt,
        CreatedAt = details.CreatedAt,
        CustomerId = details.CustomerId,
    };
}