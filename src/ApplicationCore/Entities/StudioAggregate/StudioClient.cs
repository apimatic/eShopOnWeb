using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioClientState
{
    public const string Creating = "Creating";
    public const string Active = "Active";
}

/// <summary>
/// The link between an eShop identity and its Mindbody client. The primary key is the normalised
/// identity, so the store itself refuses a second client for the same shopper.
/// </summary>
public class StudioClient
{
    public string IdentityKey { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string State { get; set; } = StudioClientState.Creating;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; }
}
