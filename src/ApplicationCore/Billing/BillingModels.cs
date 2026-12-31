using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>The signed-in shopper as the billing system needs to know them.</summary>
public record BillingShopper(string UserName, string Email);

/// <summary>A plan shoppers can subscribe to. Price and currency are null when the billing system does not state them.</summary>
public record BillingPlan(
    string Handle,
    string Name,
    string? Description,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <param name="Plans">The plans on offer.</param>
/// <param name="IsComplete">False when the catalog was too large to read in full, so plans may be missing.</param>
public record BillingPlanList(IReadOnlyList<BillingPlan> Plans, bool IsComplete);

public record BillingSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    string? State,
    bool IsLive,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

/// <param name="Subscription">The subscription the shopper now holds.</param>
/// <param name="Created">False when the shopper already held it and nothing new was created.</param>
public record SubscribeResult(BillingSubscription Subscription, bool Created);
