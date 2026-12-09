using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A durable claim taken before a write to Maxio, so a second identical request is refused
/// by the primary key instead of reaching the billing system.
/// </summary>
public class MaxioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
