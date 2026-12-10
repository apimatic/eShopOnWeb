using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one in-flight write to the billing system. The string primary key makes the store
/// refuse a second claim for the same key, before the second caller reaches Maxio.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
