using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb shopper a subscription is billed to. Built from the authenticated identity,
/// never from request input.
/// </summary>
public sealed record BillingCustomer(string UserName, string Email);

/// <summary>A recurring plan the shopper can subscribe to.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plans offered by the configured product family.</summary>
/// <param name="Truncated">
/// True when the billing system holds more plans than were read; the list is then partial.
/// </param>
public sealed record SubscriptionPlanCatalog(
    string ProductFamilyHandle,
    IReadOnlyList<SubscriptionPlan> Plans,
    bool Truncated);

/// <summary>A subscription as the billing system of record reports it.</summary>
public sealed record SubscriptionDetails(
    int SubscriptionId,
    string State,
    string? ProductHandle,
    string? ProductName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);

public enum SubscribeOutcome
{
    /// <summary>A new subscription was created by this request.</summary>
    Created,

    /// <summary>The shopper already had a live subscription to this plan; nothing new was created.</summary>
    AlreadySubscribed,

    /// <summary>
    /// The billing system may have accepted the subscription but its outcome could not be confirmed yet.
    /// It is settled on the next subscribe or my-subscriptions call; retrying never creates a duplicate.
    /// </summary>
    PendingConfirmation,
}

public sealed record SubscribeResult(
    SubscribeOutcome Outcome,
    string ProductHandle,
    SubscriptionDetails? Subscription);

/// <summary>The shopper's subscriptions plus enrollments whose outcome is still being confirmed.</summary>
public sealed record CustomerSubscriptions(
    IReadOnlyList<SubscriptionDetails> Subscriptions,
    IReadOnlyList<string> PendingConfirmationProductHandles);
