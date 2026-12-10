using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a Maxio write. The primary key (Key) is refused by the store for a second claimant.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string AttemptToken { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
