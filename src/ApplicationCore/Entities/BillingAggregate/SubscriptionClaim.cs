using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Records a user's subscription to one plan in the billing system.
/// The primary key is the deterministic claim key (customer reference + plan handle), which is also
/// sent to the billing system as the subscription's reference, so inserting this row is the claim that
/// stops a double-click from creating two subscriptions, and the key finds the subscription again
/// when a create call's outcome is unknown.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }

    public SubscriptionClaim(string claimKey, string customerReference, string planHandle, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(claimKey, nameof(claimKey));
        Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        ClaimKey = claimKey;
        CustomerReference = customerReference;
        PlanHandle = planHandle;
        Status = BillingClaimStatus.Pending;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public string ClaimKey { get; private set; }
    public string CustomerReference { get; private set; }
    public string PlanHandle { get; private set; }
    public BillingClaimStatus Status { get; private set; }
    public int? BillingCustomerId { get; private set; }
    public int? BillingSubscriptionId { get; private set; }
    public string? State { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void AttachCustomer(int billingCustomerId, DateTimeOffset now)
    {
        BillingCustomerId = billingCustomerId;
        UpdatedAt = now;
    }

    public void MarkCreated(int billingSubscriptionId, string? state, DateTimeOffset now)
    {
        BillingSubscriptionId = billingSubscriptionId;
        State = state;
        Status = BillingClaimStatus.Created;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = BillingClaimStatus.Unknown;
        UpdatedAt = now;
    }
}
