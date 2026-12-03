using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a Maxio write. The primary key is the claim key, so a second
/// claimant's insert is refused by the store. Released once the write has been settled.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
