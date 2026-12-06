using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write. The primary key is the claim key: the store refuses a second claim for the same key.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Reference { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
