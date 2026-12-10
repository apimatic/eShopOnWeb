using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a billing write is sent to Maxio. The primary key is the claim key,
/// so a second concurrent caller is refused by the store before it reaches Maxio.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; } = DateTime.UtcNow;
}
