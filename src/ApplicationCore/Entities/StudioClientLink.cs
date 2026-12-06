using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links an eShop identity (the JWT name claim) to its Mindbody client. One row per shopper:
/// the primary key is the claim that makes "create the studio client once" safe under concurrency.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Linked = "Linked";

    public string UserName { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public string State { get; set; } = Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; }
}
