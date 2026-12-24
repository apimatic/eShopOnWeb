using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Local record of the relationship between an eShopOnWeb user and their
/// Maxio Advanced Billing customer/subscription. Maxio remains the system of
/// record; this row is an auditable projection used for fast lookups and
/// idempotent enrollment.
/// </summary>
public class SubscriptionEnrollment : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionEnrollment() { }
    #pragma warning restore CS8618

    public SubscriptionEnrollment(
        string userId,
        string customerReference,
        long maxioCustomerId,
        long maxioSubscriptionId,
        string subscriptionReference,
        string planHandle,
        string planName,
        long priceInCents,
        string currency,
        string intervalUnit,
        string state,
        DateTimeOffset? nextBillingAt)
    {
        Guard.Against.NullOrEmpty(userId, nameof(userId));
        Guard.Against.NullOrEmpty(customerReference, nameof(customerReference));
        Guard.Against.NullOrEmpty(subscriptionReference, nameof(subscriptionReference));
        Guard.Against.NullOrEmpty(planHandle, nameof(planHandle));

        UserId = userId;
        CustomerReference = customerReference;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        SubscriptionReference = subscriptionReference;
        PlanHandle = planHandle;
        PlanName = planName;
        PriceInCents = priceInCents;
        Currency = currency;
        IntervalUnit = intervalUnit;
        State = state;
        NextBillingAt = nextBillingAt;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public string UserId { get; private set; }
    public string CustomerReference { get; private set; }
    public long MaxioCustomerId { get; private set; }
    public long MaxioSubscriptionId { get; private set; }
    public string SubscriptionReference { get; private set; }
    public string PlanHandle { get; private set; }
    public string PlanName { get; private set; }
    public long PriceInCents { get; private set; }
    public string Currency { get; private set; }
    public string IntervalUnit { get; private set; }
    public string State { get; private set; }
    public DateTimeOffset? NextBillingAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void UpdateFrom(
        long maxioCustomerId,
        string planName,
        long priceInCents,
        string currency,
        string intervalUnit,
        string state,
        DateTimeOffset? nextBillingAt)
    {
        MaxioCustomerId = maxioCustomerId;
        PlanName = planName;
        PriceInCents = priceInCents;
        Currency = currency;
        IntervalUnit = intervalUnit;
        State = state;
        NextBillingAt = nextBillingAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}