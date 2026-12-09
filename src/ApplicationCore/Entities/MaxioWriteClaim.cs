using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write to Maxio so a second caller doing the same write is refused by the
/// store (primary key) before it can reach the billing system.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = "Claimed";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
