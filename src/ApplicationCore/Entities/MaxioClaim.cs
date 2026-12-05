using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a Maxio write; the primary key refuses a second claim of the same key.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
