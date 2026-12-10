using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The composite primary key
/// (Scope, Key) makes the store refuse a second concurrent claim for the same operation.
/// </summary>
public class MaxioClaim
{
    public string Scope { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
