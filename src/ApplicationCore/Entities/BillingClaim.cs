using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write, held while the call to the billing provider is in flight.
/// The claim key is the primary key, so a second concurrent claim is refused by the store.
/// </summary>
public class BillingClaim
{
    public string Key { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }

    private BillingClaim() { }

    public BillingClaim(string key, DateTimeOffset createdAt)
    {
        Key = key;
        CreatedAt = createdAt;
    }
}
