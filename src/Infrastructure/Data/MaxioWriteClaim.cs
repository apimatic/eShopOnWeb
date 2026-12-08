using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A claim taken before a Maxio write is sent. The primary key makes the store refuse a second
/// concurrent claim for the same operation.
/// </summary>
public class MaxioWriteClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}
