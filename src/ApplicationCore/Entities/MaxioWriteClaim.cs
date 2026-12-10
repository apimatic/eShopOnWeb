using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a billing write. The primary key is the claim key, so the store refuses a second
/// caller's claim on the same key until the first is released.
/// </summary>
public class MaxioWriteClaim
{
    public string ClaimKey { get; private set; }
    public DateTime ClaimedAtUtc { get; private set; }

    public MaxioWriteClaim(string claimKey)
    {
        ClaimKey = claimKey;
        ClaimedAtUtc = DateTime.UtcNow;
    }
}
