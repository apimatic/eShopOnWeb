using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken in this application's own store before a write is sent to Maxio.
/// The primary key refuses a second concurrent claimer.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
