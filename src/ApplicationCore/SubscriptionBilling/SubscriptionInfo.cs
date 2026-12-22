using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// A caller's subscription as held by the billing system of record.
/// <see cref="CurrentPeriodEndsAt"/> is the next-billing date the API surfaces
/// (the provider's subscription model has no separate next-billing field).
/// </summary>
public sealed record SubscriptionInfo(
    int? Id,
    string? Reference,
    string? State,
    long? ProductPriceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    string? ProductHandle,
    string? ProductName);