using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An application-owned claim that prevents a Maxio write from being attempted twice.
/// The primary key is the refusal point: a second claim with the same key is rejected by the store
/// before any call reaches the billing provider.
/// </summary>
public class SubscriptionClaim
{
    private SubscriptionClaim()
    {
    }

    public SubscriptionClaim(string key, string kind, string reference, DateTimeOffset createdAtUtc)
    {
        Key = key;
        Kind = kind;
        Reference = reference;
        Status = SubscriptionClaimStatus.Pending;
        CreatedAtUtc = createdAtUtc;
    }

    public string Key { get; private set; } = string.Empty;
    public string Kind { get; private set; } = string.Empty;
    public string Reference { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public string? ProviderId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? SettledAtUtc { get; private set; }

    public bool IsPending => Status == SubscriptionClaimStatus.Pending;

    public void Complete(string providerId, DateTimeOffset settledAtUtc)
    {
        Status = SubscriptionClaimStatus.Completed;
        ProviderId = providerId;
        SettledAtUtc = settledAtUtc;
    }

    public void Release(DateTimeOffset releasedAtUtc)
    {
        Status = SubscriptionClaimStatus.Released;
        SettledAtUtc = releasedAtUtc;
    }
}

public static class SubscriptionClaimStatus
{
    public const string Pending = "pending";
    public const string Completed = "completed";
    public const string Released = "released";
}

public static class SubscriptionClaimKind
{
    public const string Customer = "customer";
    public const string Subscription = "subscription";
}
