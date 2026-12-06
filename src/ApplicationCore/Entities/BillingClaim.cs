using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a billing write. The string primary key is the claim's identity: the store refuses
/// a second claim for the same key, so a second caller is stopped before it reaches the billing provider.
/// </summary>
public class BillingClaim
{
    public string Id { get; private set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; private set; }

    private BillingClaim() { }

    public BillingClaim(string id, DateTimeOffset claimedAt)
    {
        Id = id;
        ClaimedAt = claimedAt;
    }
}
