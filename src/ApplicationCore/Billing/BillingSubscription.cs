using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscription as held by the billing provider (the system of record). <see cref="State"/> is the
/// provider's own state value, passed through as-is so states this application does not know still render.
/// </summary>
public sealed record BillingSubscription(
    int Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? PaymentCollectionMethod,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);
