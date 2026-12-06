using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A durable claim on a billing write (subscribe, create plan, ...). The primary key is the claim key:
/// the store refuses a second claim for the same key, which stops a duplicate request before it reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    /// <summary>The Maxio id (subscription id, ...) once the write is settled; null while in flight.</summary>
    public string? ResultId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
