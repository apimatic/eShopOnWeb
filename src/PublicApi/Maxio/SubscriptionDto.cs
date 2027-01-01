using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record SubscriptionDto(
    int SubscriptionId,
    string ProductHandle,
    string ProductName,
    long PriceInCents,
    int? BillingInterval,
    string? BillingIntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt);
