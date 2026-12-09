using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once from an eShop identity.
/// The primary key doubles as the claim that stops a second concurrent creation.
/// </summary>
public class StudioClient : IAggregateRoot
{
    public const int Claiming = 0;
    public const int Active = 1;

    /// <summary>Upper-cased eShop user name.</summary>
    public string IdentityKey { get; set; } = string.Empty;
    public int State { get; set; }
    /// <summary>Mindbody client id (RSSID), set once Active.</summary>
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
    public int Version { get; set; }
}
