using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a write to the billing system. The string key is the primary key, so the store
/// itself refuses a second claim for the same operation while the first one is in flight.
/// </summary>
public class MaxioWriteClaim : IAggregateRoot
{
    public string Key { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }

    public MaxioWriteClaim(string key, DateTimeOffset claimedAt)
    {
        Key = key;
        ClaimedAt = claimedAt;
    }
}
