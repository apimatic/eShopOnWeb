using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A plan the shopper can subscribe to.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <param name="Truncated">True when the provider had more plans than were read.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as the billing provider holds it.</summary>
public record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    string? Reference,
    DateTimeOffset? CreatedAt)
{
    /// <summary>
    /// True when the subscription is over and will not bill again. Every other state, including one
    /// this application does not recognise, counts as live and blocks a second subscription.
    /// </summary>
    public bool IsEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";
}

public record BillingCustomer(int Id);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record NewSubscription(int CustomerId, string PlanHandle, string Reference);

/// <summary>The eShop user a billing operation acts for. Built from the authenticated identity only.</summary>
public record Subscriber(string UserName, string? Email);

/// <param name="Created">False when the shopper already held the plan and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
