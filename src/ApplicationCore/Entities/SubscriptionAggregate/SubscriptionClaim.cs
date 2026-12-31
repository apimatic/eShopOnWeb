using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Short-lived "a subscribe is in progress for this shopper" marker. Its primary key is what stops two
/// concurrent requests from both reaching the billing system. It is not a record of the subscription.
/// </summary>
public class SubscriptionClaim
{
    public string CustomerReference { get; private set; }

    /// <summary>Changes every time the claim changes hands, so a stale holder cannot release it.</summary>
    public Guid Token { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
#pragma warning restore CS8618

    public SubscriptionClaim(string customerReference, Guid token, DateTimeOffset expiresAt)
    {
        CustomerReference = customerReference;
        Token = token;
        ExpiresAt = expiresAt;
    }

    public void TakeOver(Guid token, DateTimeOffset expiresAt)
    {
        Token = token;
        ExpiresAt = expiresAt;
    }

    public void ExpireAt(DateTimeOffset expiresAt) => ExpiresAt = expiresAt;
}
