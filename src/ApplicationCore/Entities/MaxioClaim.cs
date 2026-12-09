using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write to Maxio, so a second concurrent caller is refused by the store
/// (primary key) before it reaches the billing system.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Result { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
