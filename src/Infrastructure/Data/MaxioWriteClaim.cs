using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A claim taken before a write is sent to the billing system. The primary key refuses a second
/// concurrent claim for the same write.
/// </summary>
public class MaxioWriteClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}
