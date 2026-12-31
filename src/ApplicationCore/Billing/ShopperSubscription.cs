using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription as currently known by the billing system of record.
/// </summary>
/// <param name="State">Billing system state, e.g. active, trialing, past_due, canceled.</param>
/// <param name="NextBillingDate">When the next charge is due (UTC); null when nothing further will be billed.</param>
public record ShopperSubscription(
    long Id,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt);
