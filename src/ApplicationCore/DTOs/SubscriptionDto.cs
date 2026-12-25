using System;

namespace Microsoft.eShopWeb.ApplicationCore.DTOs;

public sealed record SubscriptionDto(
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate);
