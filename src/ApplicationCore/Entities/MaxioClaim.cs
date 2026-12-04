using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a billing write. The primary key refuses a second concurrent claim.
/// </summary>
public class MaxioClaim
{
    public MaxioClaim(string key, DateTime claimedAtUtc)
    {
        Key = key;
        ClaimedAtUtc = claimedAtUtc;
    }

    public string Key { get; private set; }
    public DateTime ClaimedAtUtc { get; private set; }
}
