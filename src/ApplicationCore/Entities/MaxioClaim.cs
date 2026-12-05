using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken in the application's own database before a write to the billing system,
/// so that a second identical request is refused by the primary key before it reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Value { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
