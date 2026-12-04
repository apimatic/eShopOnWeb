using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links an eShop identity to its Mindbody client. The row is inserted (state Pending) before the
/// client is created in Mindbody; its primary key makes the claim.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Active = "Active";

    /// <summary>Upper-cased eShop user name (primary key).</summary>
    public string UserKey { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
