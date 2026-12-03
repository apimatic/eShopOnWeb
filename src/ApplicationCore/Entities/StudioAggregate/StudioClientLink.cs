using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (JWT name) to its single studio (Mindbody) client.
/// The primary key (BuyerId) is the claim that keeps a shopper from becoming two clients.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Linked = "Linked";

    public string BuyerId { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int? HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
