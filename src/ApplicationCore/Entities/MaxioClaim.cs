using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim written before a Maxio call, so a second concurrent caller is refused by the primary key.
/// </summary>
public class MaxioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
