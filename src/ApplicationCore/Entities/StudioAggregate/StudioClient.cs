using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (the BuyerId) to its Mindbody client. The row is the claim: its primary key
/// (BuyerId) is refused by the store when a second request tries to create the same client.
/// </summary>
public class StudioClient
{
    public string BuyerId { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int? HomeLocationId { get; set; }
    /// <summary>Creating or Ready.</summary>
    public string State { get; set; } = StudioClientState.Creating;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioClientState
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";
}
