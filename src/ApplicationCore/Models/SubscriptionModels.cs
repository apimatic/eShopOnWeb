using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

public sealed record SubscriptionPlan(
    int? ProductId,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    int? DefaultPricePointId,
    bool RequiresPaymentMethod);

public sealed record SubscriptionPlanList(
    IReadOnlyList<SubscriptionPlan> Plans,
    bool IsTruncated);

public sealed record SubscriptionView(
    int? SubscriptionId,
    string Reference,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingDateUtc,
    DateTimeOffset? NextAssessmentAtUtc,
    DateTimeOffset? ActivatedAtUtc,
    DateTimeOffset? ExpiresAtUtc);

public sealed record SubscribeResult(
    SubscriptionView Subscription,
    bool AlreadyExisted);

public sealed record MaxioCustomerSnapshot(
    int CustomerId,
    string Reference,
    string Email,
    string FirstName,
    string LastName);

public sealed record MaxioSubscriptionSnapshot(
    int SubscriptionId,
    string Reference,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingDateUtc,
    DateTimeOffset? NextAssessmentAtUtc,
    DateTimeOffset? ActivatedAtUtc,
    DateTimeOffset? ExpiresAtUtc);
