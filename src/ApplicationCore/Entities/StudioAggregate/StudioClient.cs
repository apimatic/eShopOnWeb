using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioClaimState
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";
}

/// <summary>
/// Claim for the one studio (Mindbody) client of an eShop user. The primary key is the
/// normalized eShop user name, so a second insert for the same user is refused by the store.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    /// <summary>The client reference chosen by this app and sent as NewId; also the Mindbody client id.</summary>
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public string State { get; set; } = StudioClaimState.Pending;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    /// <summary>Concurrency token: two takers of a stale claim cannot both win.</summary>
    public int Attempt { get; set; }
}
