using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The primary key (<see cref="Key"/>) makes the store
/// refuse a second claim for the same operation.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Value { get; set; }
    public DateTime CreatedUtc { get; set; }
}
