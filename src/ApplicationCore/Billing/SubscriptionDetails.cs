using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription as currently recorded by the billing system.
/// </summary>
/// <param name="NextBillingDate">Null when no further charge is scheduled, e.g. a canceled subscription.</param>
public record SubscriptionDetails(
    long Id,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string? Currency,
    int? BillingInterval,
    string? BillingIntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt);
