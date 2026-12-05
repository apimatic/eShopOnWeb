using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The primary key refuses a second
/// concurrent claim for the same operation.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
