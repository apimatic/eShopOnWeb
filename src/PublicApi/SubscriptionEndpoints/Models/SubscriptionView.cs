using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Models;

public sealed record SubscriptionView(
    int Id,
    string Reference,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingAtUtc);
