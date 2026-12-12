using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A plan (Maxio product) offered for subscription.</summary>
public sealed record BillingPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequiresPaymentMethod);

/// <summary>
/// The plans of the configured product family. <see cref="IsPartial"/> is true when the page cap stopped
/// the walk before Maxio signalled the last page, so the list may be missing plans.
/// </summary>
public sealed record PlanCatalog(IReadOnlyList<BillingPlan> Plans, bool IsPartial);

/// <summary>The fields of a Maxio subscription this application shows.</summary>
public sealed record BillingSubscription(
    int Id,
    string? Reference,
    string? State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    int? CustomerId);

/// <summary>Input for creating a Maxio customer.</summary>
public sealed record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);
