using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A recurring plan offered by the billing system of record.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <param name="IsTruncated">True when the billing system held more plans than were read.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

/// <summary>A shopper's subscription as the billing system reports it.</summary>
public record CustomerSubscription(
    int? Id,
    string? State,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CreatedAt)
{
    /// <summary>
    /// False once the subscription has reached the end of its life. A live subscription (including one
    /// that is on hold or suspended, and can resume) blocks a second subscription to the same plan.
    /// </summary>
    public bool IsLive => State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");
}

/// <summary>The eShopOnWeb user who is subscribing; identity always comes from the caller's token.</summary>
public record Subscriber(string UserName, string Email);

/// <summary>What the billing system needs to know to create a customer.</summary>
public record BillingCustomerProfile(string Reference, string Email, string FirstName, string LastName);

public enum SubscribeOutcome
{
    /// <summary>A new subscription was created.</summary>
    Created,

    /// <summary>The shopper already had a live subscription to the plan; nothing was created.</summary>
    AlreadySubscribed,

    /// <summary>The billing system may or may not have created the subscription; it could not be confirmed yet.</summary>
    Pending
}

public record SubscribeResult(SubscribeOutcome Outcome, string PlanHandle, CustomerSubscription? Subscription);
