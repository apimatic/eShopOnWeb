using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a Maxio write, stored in the application's own database. The primary key (Key) refuses a
/// second claim, so a second caller is stopped before it reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Value { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
}
