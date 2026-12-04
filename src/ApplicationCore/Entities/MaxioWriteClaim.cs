using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write is sent to Maxio. The composite primary key (Operation, Key)
/// makes the store refuse a second claim for the same write while the first is in flight.
/// </summary>
public class MaxioWriteClaim
{
    public string Operation { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
