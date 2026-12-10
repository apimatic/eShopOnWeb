using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a write is sent to Maxio, so that a second identical
/// request is refused by the store (primary key) before it reaches the billing system.
/// </summary>
public class MaxioClaim
{
    public string ClaimKey { get; private set; }
    public DateTime CreatedUtc { get; private set; }

    public MaxioClaim(string claimKey)
    {
        ClaimKey = claimKey;
        CreatedUtc = DateTime.UtcNow;
    }
}
