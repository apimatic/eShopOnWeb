using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>
/// The billing-system view of a customer's subscription.
/// </summary>
public sealed record SubscriptionSummary(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt)
{
    public decimal? Price => PriceInCents is null ? null : PriceInCents.Value / 100m;
}