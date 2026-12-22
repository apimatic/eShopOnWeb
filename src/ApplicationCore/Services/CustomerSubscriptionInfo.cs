using System;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// A Maxio subscription belonging to one customer, projected for the eShopOnWeb account view.
/// <see cref="State"/> is the raw wire value of the Maxio subscription state
/// ("active", "pending", "past_due", …). <see cref="NextBillingAt"/> is read defensively from
/// the provider's response extension data and is null when the provider did not send it;
/// <see cref="CurrentPeriodEndsAt"/> is the declared period-end fact returned alongside it.
/// </summary>
public sealed record CustomerSubscriptionInfo(
    int? Id,
    string? State,
    string? Reference,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    long? ProductPriceInCents,
    string? ProductHandle,
    string? ProductName);