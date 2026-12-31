using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A recurring plan offered by the configured product family.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal? Price,
    int? Interval,
    string? IntervalUnit,
    string FamilyHandle);

/// <param name="IsTruncated">True when the billing system holds more plans than were read.</param>
public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

public record BillingCustomer(int Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record NewSubscription(int CustomerId, string PlanHandle, string Reference);

/// <param name="IsLive">
/// False only when the subscription has definitely ended. Any state that can still bill, or that
/// is not recognized, counts as live, so that it blocks a duplicate.
/// </param>
public record CustomerSubscription(
    int Id,
    string? Reference,
    string State,
    bool IsLive,
    string? PlanHandle,
    string? PlanName,
    string? FamilyHandle,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    bool CancelAtEndOfPeriod);

/// <param name="Created">False when the shopper already had a live subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
