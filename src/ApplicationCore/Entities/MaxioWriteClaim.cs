using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write to Maxio, so a second caller trying the same write is refused
/// by the store (primary key) before it reaches Maxio.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
