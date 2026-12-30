using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The eShopOnWeb user as the billing system knows them. <see cref="Reference"/> is the Maxio customer reference.</summary>
public sealed record BillingCustomer(string Reference, string Email, string FirstName, string LastName);

/// <summary>A plan offered for subscription (a product of the configured Maxio product family).</summary>
public sealed record BillingPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plans offered. <see cref="Truncated"/> is true when the listing stopped at the page cap.</summary>
public sealed record PlanCatalog(IReadOnlyList<BillingPlan> Plans, bool Truncated);

/// <summary>A subscription as reported back to the shopper.</summary>
public sealed record BillingSubscription(
    int Id,
    string State,
    bool IsLive,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt);

/// <summary>Result of a subscribe: <see cref="Created"/> is false when an existing live subscription answered the request.</summary>
public sealed record SubscribeResult(BillingSubscription Subscription, bool Created);
