using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// App-owned claim that serialises Maxio customer creation for one eShopOnWeb identity.
/// The primary key is the user key, so the store itself rejects a second concurrent claim.
/// </summary>
public sealed class MaxioCustomerClaim : IAggregateRoot
{
    private MaxioCustomerClaim()
    {
    }

    public MaxioCustomerClaim(string userKey, DateTimeOffset createdAtUtc)
    {
        UserKey = userKey;
        CreatedAtUtc = createdAtUtc;
    }

    public string UserKey { get; private set; } = string.Empty;
    public int MaxioCustomerId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public string Status { get; private set; } = SubscriptionClaimStatus.Pending;

    public void Complete(int maxioCustomerId)
    {
        MaxioCustomerId = maxioCustomerId;
        Status = SubscriptionClaimStatus.Confirmed;
    }

    public void MarkUnknown() => Status = SubscriptionClaimStatus.Unknown;
}

public static class SubscriptionClaimStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Unknown = "unknown";
}
