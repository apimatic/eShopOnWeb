using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Local record of a shopper's enrollment in a recurring plan. The billing system of record is the
/// external provider (Maxio); this row exists for two reasons:
/// <list type="number">
/// <item>It is the <b>claim</b>: its primary key is the shopper's user key, so a second concurrent
/// subscribe attempt for the same shopper is refused by the store before it can reach the provider.</item>
/// <item>It maps the shopper to the provider's customer / subscription ids and the deterministic
/// references used to find them again after a failure or a restart.</item>
/// </list>
/// </summary>
public class SubscriptionEnrollment : IAggregateRoot
{
    public const int MaxUserKeyLength = 256;
    public const int MaxReferenceLength = 255;
    public const int MaxPlanHandleLength = 255;

    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionEnrollment() { }
    #pragma warning restore CS8618

    private SubscriptionEnrollment(string userKey, string customerReference, string subscriptionReference,
        string planHandle, DateTimeOffset now)
    {
        UserKey = userKey;
        CustomerReference = customerReference;
        SubscriptionReference = subscriptionReference;
        PlanHandle = planHandle;
        State = SubscriptionEnrollmentState.Claimed;
        ClaimedAt = now;
        UpdatedAt = now;
    }

    /// <summary>Primary key: the normalized eShop user name taken from the caller's token.</summary>
    public string UserKey { get; private set; }

    /// <summary>The provider customer reference this shopper is created/looked up by.</summary>
    public string CustomerReference { get; private set; }

    /// <summary>The provider subscription reference this shopper's subscription is created/looked up by.</summary>
    public string SubscriptionReference { get; private set; }

    /// <summary>The plan handle requested (or, once active, the plan the provider reports).</summary>
    public string PlanHandle { get; private set; }

    public SubscriptionEnrollmentState State { get; private set; }

    public int? BillingCustomerId { get; private set; }

    public int? BillingSubscriptionId { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static SubscriptionEnrollment Claim(string userKey, string customerReference,
        string subscriptionReference, string planHandle, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(userKey, nameof(userKey));
        Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        Guard.Against.NullOrWhiteSpace(subscriptionReference, nameof(subscriptionReference));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        Guard.Against.OutOfRange(userKey.Length, nameof(userKey), 1, MaxUserKeyLength);
        Guard.Against.OutOfRange(customerReference.Length, nameof(customerReference), 1, MaxReferenceLength);
        Guard.Against.OutOfRange(subscriptionReference.Length, nameof(subscriptionReference), 1, MaxReferenceLength);

        return new SubscriptionEnrollment(userKey, customerReference, subscriptionReference, planHandle, now);
    }

    public void LinkCustomer(int billingCustomerId, DateTimeOffset now)
    {
        BillingCustomerId = billingCustomerId;
        if (State == SubscriptionEnrollmentState.Claimed)
        {
            State = SubscriptionEnrollmentState.CustomerLinked;
        }
        UpdatedAt = now;
    }

    /// <summary>Marks that the subscription create is about to be sent to the provider.</summary>
    public void MarkSubscriptionRequested(DateTimeOffset now)
    {
        State = SubscriptionEnrollmentState.SubscriptionRequested;
        UpdatedAt = now;
    }

    public void Activate(int billingSubscriptionId, int? billingCustomerId, string? planHandle, DateTimeOffset now)
    {
        BillingSubscriptionId = billingSubscriptionId;
        if (billingCustomerId.HasValue)
        {
            BillingCustomerId = billingCustomerId;
        }
        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            PlanHandle = planHandle;
        }
        State = SubscriptionEnrollmentState.Active;
        UpdatedAt = now;
    }

    /// <summary>
    /// The subscription create may or may not have landed at the provider (connection dropped, timed out,
    /// or the confirming re-read failed). The row is kept — still blocking new claims — until a later
    /// request settles it by reference.
    /// </summary>
    public void MarkOutcomeUnknown(DateTimeOffset now)
    {
        State = SubscriptionEnrollmentState.OutcomeUnknown;
        UpdatedAt = now;
    }

    /// <summary>True when the request that holds this claim can no longer be running.</summary>
    public bool IsAbandoned(DateTimeOffset now, TimeSpan inFlightLimit) =>
        State is SubscriptionEnrollmentState.Claimed
            or SubscriptionEnrollmentState.CustomerLinked
            or SubscriptionEnrollmentState.SubscriptionRequested
        && now - UpdatedAt > inFlightLimit;

    /// <summary>True when the row needs a provider re-read before it can be trusted.</summary>
    public bool NeedsSettlement(DateTimeOffset now, TimeSpan inFlightLimit) =>
        State == SubscriptionEnrollmentState.OutcomeUnknown || IsAbandoned(now, inFlightLimit);
}
