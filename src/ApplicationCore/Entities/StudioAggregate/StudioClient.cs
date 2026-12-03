using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (the JWT name) to its Mindbody client. The row is also the claim that stops the
/// client being created twice: BuyerId is the primary key.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Active = "Active";

    public string BuyerId { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int HomeLocationId { get; set; }
    public string State { get; set; } = Creating;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Optimistic-concurrency token: every state change bumps it, so a second writer is refused.</summary>
    public int Version { get; set; }
}
