using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a billing write is sent to Maxio, so a concurrent duplicate is refused
/// by the store (primary key on <see cref="Key"/>) before it reaches the provider.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    public string Key { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }

    public BillingClaim(string key, DateTimeOffset claimedAt)
    {
        Key = key;
        ClaimedAt = claimedAt;
    }
}
