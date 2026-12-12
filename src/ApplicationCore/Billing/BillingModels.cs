using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A recurring plan offered by the billing provider.</summary>
public sealed record BillingPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans this application offers. <see cref="IsPartial"/> is true when the provider listing was cut
/// short by the page cap, so a plan missing from <see cref="Plans"/> is not proof that it does not exist.
/// </summary>
public sealed record BillingPlanCatalog(IReadOnlyList<BillingPlan> Plans, bool IsPartial);

public sealed record BillingCustomer(int Id, string? Reference);

public sealed record NewBillingCustomer(string FirstName, string LastName, string Email, string Reference);

/// <summary>A subscription as reported by the billing provider.</summary>
public sealed record BillingSubscription(
    int Id,
    string? Reference,
    int? CustomerId,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);
