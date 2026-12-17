using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public class MaxioCustomerMapping
{
    public string UserIdentity { get; private set; } = string.Empty;
    public string Reference { get; private set; } = string.Empty;
    public int? MaxioCustomerId { get; private set; }
    public string State { get; private set; } = MaxioClaimStates.Claimed;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private MaxioCustomerMapping()
    {
    }

    public MaxioCustomerMapping(string userIdentity, string reference)
    {
        UserIdentity = userIdentity;
        Reference = reference;
        State = MaxioClaimStates.Claimed;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public void MarkReady(int maxioCustomerId)
    {
        MaxioCustomerId = maxioCustomerId;
        State = MaxioClaimStates.Ready;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown()
    {
        State = MaxioClaimStates.Unknown;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
