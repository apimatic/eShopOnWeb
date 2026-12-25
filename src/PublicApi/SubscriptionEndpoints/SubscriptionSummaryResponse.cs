using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionSummaryResponse(
    string Status,
    int? SubscriptionId,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    decimal? Price,
    string? CurrencyCode,
    string? State,
    DateTimeOffset? NextBillingDate);
