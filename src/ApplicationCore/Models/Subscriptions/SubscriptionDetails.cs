using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

/// <summary>
/// The state Maxio reports back for one eShopOnWeb subscription.
/// </summary>
public sealed record SubscriptionDetails(
    int Id,
    string Reference,
    string State,
    string PlanHandle,
    string PlanName,
    decimal Price,
    int Interval,
    string IntervalUnit,
    string? PricePointName,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    int CustomerId);
