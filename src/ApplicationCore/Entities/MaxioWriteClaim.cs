using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a write to Maxio, so a second concurrent caller is refused by the
/// primary key before it reaches the billing system.
/// </summary>
public class MaxioWriteClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}
