using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>The shop user a billing customer belongs to.</summary>
public record BillingUser(string UserName, string Email);

/// <summary>A plan on offer. <paramref name="Currency"/> is null when the provider could not report it.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary><paramref name="IsTruncated"/> is true when the shop offers more plans than are listed here.</summary>
public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

/// <summary>A user's subscription as the billing provider reports it.</summary>
public record UserSubscription(
    string Id,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod);

/// <summary><paramref name="AlreadySubscribed"/> is true when no new subscription was created.</summary>
public record SubscribeResult(UserSubscription Subscription, bool AlreadySubscribed);
