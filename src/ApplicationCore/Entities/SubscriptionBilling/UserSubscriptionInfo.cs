using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

/// <summary>
/// One of the caller's subscriptions as Maxio (the billing system of record) reports it:
/// plan, price, state and next-billing-date, confirmed back to the user after subscribing.
/// Application-level projection — no SDK types cross the layer boundary.
/// </summary>
public sealed record UserSubscriptionInfo(
    string? Reference,
    int? SubscriptionId,
    string? State,
    string? ProductHandle,
    string? ProductName,
    long? ProductPriceInCents,
    long? CurrentBillingAmountInCents,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? ActivatedAt);