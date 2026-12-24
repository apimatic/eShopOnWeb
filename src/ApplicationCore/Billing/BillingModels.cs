using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record BillingUserContext(string UserId, string UserName, string Email);

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

public sealed record SubscriptionPlanListResult(
    IReadOnlyList<SubscriptionPlan> Plans,
    bool Truncated,
    int? NextPage);

public enum SubscriptionEnrollmentStatus
{
    Created,
    Existing,
    Pending,
    InFlight
}

public sealed record SubscriptionEnrollmentResult(
    SubscriptionEnrollmentStatus Status,
    string Reference,
    string PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    int? SubscriptionId,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt,
    string? Message = null);

public sealed record CustomerSubscription(
    int SubscriptionId,
    string Reference,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt,
    int Interval,
    string IntervalUnit);

public sealed record CustomerSubscriptionListResult(
    IReadOnlyList<CustomerSubscription> Subscriptions,
    int PendingCount,
    int SkippedCount);