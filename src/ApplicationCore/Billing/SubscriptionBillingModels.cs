using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionPlan(
    int? Id,
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    bool? Taxable,
    int? ProductPricePointId,
    string? ProductPricePointHandle);

public sealed record PlanCatalogResult(
    IReadOnlyList<SubscriptionPlan> Plans,
    bool Truncated);

public sealed record SubscriptionDetails(
    int? Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    int? CustomerId);

public sealed record SubscribeResult(
    SubscriptionDetails Subscription,
    bool Created);

