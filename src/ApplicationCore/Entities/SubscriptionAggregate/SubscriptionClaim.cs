using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Local record of one user's membership in one product family (a set of tiered plans). The row is written
/// before the billing system is called and is the duplicate-prevention claim for "create subscription": its
/// primary key is derived from (user, product family), so a double-submit — or two different plans requested at
/// once — is refused by the store, and a shopper holds at most one live plan per family.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
    #pragma warning restore CS8618

    public SubscriptionClaim(string userName, string productFamilyHandle, string planHandle, string reference, DateTimeOffset now)
    {
        UserName = Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        ProductFamilyHandle = Guard.Against.NullOrWhiteSpace(productFamilyHandle, nameof(productFamilyHandle));
        ClaimKey = BuildKey(userName, productFamilyHandle);
        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        Reference = Guard.Against.NullOrWhiteSpace(reference, nameof(reference));
        State = BillingClaimState.Pending;
        ClaimedAt = now;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public static string BuildKey(string userName, string productFamilyHandle) => $"{userName}|{productFamilyHandle}";

    /// <summary>Primary key: "{userName}|{productFamilyHandle}".</summary>
    public string ClaimKey { get; private set; }

    public string UserName { get; private set; }

    public string ProductFamilyHandle { get; private set; }

    /// <summary>The plan this claim enrolls (or enrolled) the user in.</summary>
    public string PlanHandle { get; private set; }

    /// <summary>Reference sent with the create call; used to find the subscription again if the outcome is unknown.</summary>
    public string Reference { get; private set; }

    /// <summary>The billing system's subscription id, once known.</summary>
    public int? ExternalSubscriptionId { get; private set; }

    public BillingClaimState State { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic-concurrency token: taking over a stale claim changes it, so only one taker wins.</summary>
    public Guid Version { get; private set; }

    public bool IsLeaseExpired(DateTimeOffset now, TimeSpan lease) => now - ClaimedAt > lease;

    public void MarkCreated(int externalSubscriptionId, string planHandle, DateTimeOffset now)
    {
        ExternalSubscriptionId = externalSubscriptionId;
        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        State = BillingClaimState.Completed;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        State = BillingClaimState.Unknown;
        UpdatedAt = now;
    }

    /// <summary>
    /// Takes over a stale claim for <paramref name="planHandle"/>. Pass a new reference only when the previous
    /// write is known not to exist (or has ended); keep the old one while its outcome is still unknown.
    /// </summary>
    public void Reclaim(DateTimeOffset now, string planHandle, string? newReference = null)
    {
        if (newReference is not null)
        {
            Reference = newReference;
            ExternalSubscriptionId = null;
        }
        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        State = BillingClaimState.Pending;
        ClaimedAt = now;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
