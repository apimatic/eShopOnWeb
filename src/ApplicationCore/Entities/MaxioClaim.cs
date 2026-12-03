using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write, taken before the Maxio call so that a second caller is stopped
/// by the store (primary key) before it reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Result { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
