using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>A subscribable plan as published by the billing provider.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    string? PricePointName);

/// <summary>The minimum shopper information needed to create a customer at the provider.</summary>
public sealed record SubscriptionSubscriber(
    string UserId,
    string Email,
    string FirstName,
    string LastName);

/// <summary>The provider's view of a subscription, projected for display in the app.</summary>
public sealed record SubscriptionDetails(
    long Id,
    string State,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    long? CustomerId,
    string? CustomerReference,
    DateTimeOffset? ActivatedAt);
