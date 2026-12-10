using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write is sent to Maxio, so that a second caller asking for the same
/// operation is refused by the store (primary key) before it reaches the billing system.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
