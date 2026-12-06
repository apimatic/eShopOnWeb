using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity (the JWT name) to its Mindbody client. The row is the claim that makes
/// "create the client once" safe: the primary key refuses a second row for the same shopper.
/// </summary>
public class StudioClient
{
    public const string PENDING = "Pending";
    public const string LINKED = "Linked";

    public string BuyerName { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string State { get; set; } = PENDING;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
