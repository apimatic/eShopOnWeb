using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on an in-flight billing write. The string key is the primary key, so a second
/// insert with the same key is refused by the store.
/// </summary>
public class MaxioClaim
{
    public string Key { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }

    public MaxioClaim(string key, DateTimeOffset claimedAt)
    {
        Key = key;
        ClaimedAt = claimedAt;
    }
}
