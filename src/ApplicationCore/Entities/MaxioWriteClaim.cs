using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a Maxio write, made before the SDK call. The primary key refuses a second claim
/// for the same key, so a concurrent duplicate never reaches Maxio.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Value { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
