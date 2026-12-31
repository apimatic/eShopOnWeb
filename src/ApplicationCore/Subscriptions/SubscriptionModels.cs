using System;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user who is subscribing. <see cref="CustomerReference"/> is the stable key that links
/// this user to their customer record in the billing system.
/// </summary>
public record Subscriber(string CustomerReference, string Email, string FirstName, string LastName)
{
    /// <summary>
    /// Builds a subscriber from a shop account. The reference is the user name, which (unlike the Identity
    /// row id) stays the same if the identity store is rebuilt, so a user never gets a second billing customer.
    /// eShopOnWeb accounts carry no personal name, but the billing system requires one, so it is derived
    /// from the email address.
    /// </summary>
    public static Subscriber FromAccount(string userName, string? email)
    {
        var address = string.IsNullOrWhiteSpace(email) ? userName : email;
        var parts = address.Split('@')[0].Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : "Shop";
        var lastName = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Customer";

        return new Subscriber(userName.ToLowerInvariant(), address, firstName, lastName);
    }
}

/// <summary>A recurring plan offered for sale, as defined in the billing system.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>A subscription held by a customer, as recorded in the billing system.</summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    /// <summary>True once the subscription can no longer bill again without a new signup.</summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>The next date the customer will be billed, or null if no further billing is scheduled.</summary>
    public DateTimeOffset? NextBillingAt => HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

/// <summary>Outcome of a subscribe request.</summary>
/// <param name="Subscription">The subscription the user now holds.</param>
/// <param name="Created">False when the user already held this plan and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
