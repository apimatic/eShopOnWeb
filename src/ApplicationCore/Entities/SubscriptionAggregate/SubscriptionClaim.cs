using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionClaimStatus
{
    InProgress = 0,
    OutcomeUnknown = 1,
    Completed = 2
}

/// <summary>
/// One row per shopper, held while a subscribe request writes to the billing system so that a second
/// request cannot write at the same time. The primary key makes the claim exclusive. It also records
/// the shopper's latest billing ids, but the billing system stays the source of truth for reads.
/// </summary>
public class SubscriptionClaim
{
    /// <summary>The shopper's customer reference in the billing system.</summary>
    public string Id { get; private set; }

    /// <summary>Identifies the current holder, and is the concurrency token for every change.</summary>
    public Guid AttemptId { get; private set; }

    public SubscriptionClaimStatus Status { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }
    public DateTimeOffset? OutcomeUnknownSince { get; private set; }
    public string? SubscriptionReference { get; private set; }
    public int? BillingCustomerId { get; private set; }
    public int? BillingSubscriptionId { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }

    public SubscriptionClaim(string customerReference, DateTimeOffset now)
    {
        Guard.Against.NullOrEmpty(customerReference, nameof(customerReference));
        Id = customerReference;
        AttemptId = Guid.NewGuid();
        ClaimedAt = now;
    }

    /// <summary>False only while another request holds the claim and its lease has not expired.</summary>
    public bool CanBeTakenOver(DateTimeOffset now, TimeSpan lease) =>
        Status != SubscriptionClaimStatus.InProgress || now - ClaimedAt >= lease;

    public void TakeOver(DateTimeOffset now)
    {
        // A holder that vanished may have written to the billing system before it did.
        if (Status == SubscriptionClaimStatus.InProgress)
        {
            OutcomeUnknownSince ??= ClaimedAt;
        }

        AttemptId = Guid.NewGuid();
        Status = SubscriptionClaimStatus.InProgress;
        ClaimedAt = now;
    }

    public void AboutToCreate(string subscriptionReference) => SubscriptionReference = subscriptionReference;

    public void MarkOutcomeUnknown(DateTimeOffset since)
    {
        Status = SubscriptionClaimStatus.OutcomeUnknown;
        OutcomeUnknownSince = since;
    }

    public void Complete(int billingCustomerId, int billingSubscriptionId, string? subscriptionReference)
    {
        Status = SubscriptionClaimStatus.Completed;
        OutcomeUnknownSince = null;
        BillingCustomerId = billingCustomerId;
        BillingSubscriptionId = billingSubscriptionId;
        SubscriptionReference = subscriptionReference;
    }
}
