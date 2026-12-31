using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan offered by the billing system.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// The eShopOnWeb user as the billing system needs to know them.
/// </summary>
public record Subscriber(string Reference, string Email, string FirstName, string LastName)
{
    private const string ReferencePrefix = "eshoponweb:";

    /// <summary>
    /// Builds a subscriber from the user name. The user name (not the identity database key) is the
    /// billing reference because it stays the same when the user store is rebuilt, and it is what
    /// the rest of eShopOnWeb already uses as the buyer id.
    /// </summary>
    public static Subscriber ForUser(string userName, string? email)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        var address = string.IsNullOrWhiteSpace(email) ? userName : email;
        var localPart = address.Split('@')[0];

        return new Subscriber(
            ReferencePrefix + userName.ToLowerInvariant(),
            address,
            string.IsNullOrWhiteSpace(localPart) ? address : localPart,
            "eShopOnWeb");
    }
}

/// <summary>
/// A customer record held by the billing system.
/// </summary>
public record BillingCustomer(long Id, string? Reference);

/// <summary>
/// A subscription held by the billing system. <see cref="PlanHandle"/> and the plan related values are
/// null for subscriptions that are not attached to a plan.
/// </summary>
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
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    /// <summary>
    /// False only for states from which the subscription will never bill again. Any other state,
    /// including one this code does not know about, counts as live so that a user is never
    /// enrolled twice on the same plan.
    /// </summary>
    public bool IsLive => State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");
}

/// <param name="Subscription">The subscription the user now holds for the plan.</param>
/// <param name="Created">False when the user already held it and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
