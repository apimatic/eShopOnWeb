using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A plan (Maxio product) offered by the configured product family.</summary>
public record SubscriptionPlan(
    int? ProviderProductId,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans read from Maxio. <see cref="IsComplete"/> is false when the read stopped at its page cap with more
/// pages possibly remaining — the list must then not be treated as exhaustive.
/// </summary>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

/// <summary>What this app needs to create a Maxio customer.</summary>
public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

/// <summary>A subscription as Maxio reports it, reduced to what this API returns.</summary>
public record SubscriptionSnapshot(
    int? ProviderSubscriptionId,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    string? ProductFamilyHandle,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt);

/// <summary>The authenticated eShopOnWeb user, resolved from the JWT.</summary>
public record BillingUser(string UserId, string UserName, string? Email);
