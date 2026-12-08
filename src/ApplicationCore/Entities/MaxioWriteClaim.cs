using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken (by primary key) before a write is sent to Maxio, so that a second concurrent
/// caller for the same operation is refused by the store before it reaches the billing provider.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Payload { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
}
