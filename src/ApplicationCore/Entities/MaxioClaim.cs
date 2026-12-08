using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a Maxio write, made before the SDK call. The primary key (Key) makes a second
/// concurrent claim fail in the store, so the duplicate never reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = "Pending";
    public int? MaxioId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
