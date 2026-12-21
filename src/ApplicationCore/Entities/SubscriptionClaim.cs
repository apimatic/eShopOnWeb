using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An application-owned claim that serializes a Maxio write for one eShopOnWeb identity.
/// The natural key is enforced by the store, so a double-click cannot reach the provider twice.
/// </summary>
public sealed class SubscriptionClaim : BaseEntity
{
    public string Key { get; private set; } = string.Empty;
    public SubscriptionClaimKind Kind { get; private set; }
    public SubscriptionClaimStatus Status { get; private set; }
    public string Reference { get; private set; } = string.Empty;
    public string? PlanHandle { get; private set; }
    public int? MaxioCustomerId { get; private set; }
    public int? SubscriptionId { get; private set; }
    public string? State { get; private set; }
    public long? PriceInCents { get; private set; }
    public DateTimeOffset? NextBillingAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }

    private SubscriptionClaim()
    {
    }

    private SubscriptionClaim(string key, SubscriptionClaimKind kind, string reference, string? planHandle, DateTimeOffset now)
    {
        Key = key;
        Kind = kind;
        Status = SubscriptionClaimStatus.Pending;
        Reference = reference;
        PlanHandle = planHandle;
        CreatedAt = now;
    }

    public static SubscriptionClaim ForCustomer(string key, string reference, DateTimeOffset now) =>
        new(key, SubscriptionClaimKind.Customer, reference, null, now);

    public static SubscriptionClaim ForSubscription(string key, string reference, string planHandle, DateTimeOffset now) =>
        new(key, SubscriptionClaimKind.Subscription, reference, planHandle, now);

    public void MarkActive(int maxioId, string? state, long? priceInCents, DateTimeOffset? nextBillingAt, DateTimeOffset now)
    {
        Status = SubscriptionClaimStatus.Active;
        if (Kind == SubscriptionClaimKind.Customer)
            MaxioCustomerId = maxioId;
        else
            SubscriptionId = maxioId;
        State = state;
        PriceInCents = priceInCents;
        NextBillingAt = nextBillingAt;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = SubscriptionClaimStatus.Unknown;
        UpdatedAt = now;
    }
}

public enum SubscriptionClaimKind
{
    Customer = 1,
    Subscription = 2
}

public enum SubscriptionClaimStatus
{
    Pending = 1,
    Active = 2,
    Unknown = 3
}
