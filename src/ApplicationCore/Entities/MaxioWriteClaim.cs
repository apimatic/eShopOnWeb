using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write is sent to the billing system, so that a second caller
/// asking for the same write is stopped before it reaches Maxio. The key is the primary key:
/// the store itself refuses a second claim for the same key.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; } = DateTime.UtcNow;
}
