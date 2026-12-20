using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Local mirror of a Maxio subscription. Maxio remains the billing system of record;
/// this row lets eShopOnWeb relate a JWT identity to a provider subscription.
/// </summary>
public class Subscription : BaseEntity, IAggregateRoot
{
    public string UserId { get; private set; } = string.Empty;
    public int MaxioCustomerId { get; private set; }
    public int MaxioSubscriptionId { get; private set; }
    public string Reference { get; private set; } = string.Empty;
    public string PlanHandle { get; private set; } = string.Empty;
    public string? PlanName { get; private set; }
    public long PriceInCents { get; private set; }
    public string State { get; private set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; private set; }
    public DateTimeOffset? NextAssessmentAt { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    private Subscription()
    {
    }

    public Subscription(
        string userId,
        int maxioCustomerId,
        int maxioSubscriptionId,
        string reference,
        string planHandle,
        string? planName,
        long priceInCents,
        string state,
        DateTimeOffset? nextBillingDate,
        DateTimeOffset? nextAssessmentAt,
        DateTimeOffset createdAtUtc)
    {
        UserId = userId;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        Reference = reference;
        PlanHandle = planHandle;
        PlanName = planName;
        PriceInCents = priceInCents;
        State = state;
        NextBillingDate = nextBillingDate;
        NextAssessmentAt = nextAssessmentAt;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public void Update(
        string? planName,
        long priceInCents,
        string state,
        DateTimeOffset? nextBillingDate,
        DateTimeOffset? nextAssessmentAt,
        DateTimeOffset updatedAtUtc)
    {
        PlanName = planName;
        PriceInCents = priceInCents;
        State = state;
        NextBillingDate = nextBillingDate;
        NextAssessmentAt = nextAssessmentAt;
        UpdatedAtUtc = updatedAtUtc;
    }
}
