using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Link between an eShop identity and its studio (Mindbody) client. The primary key is the claim:
/// a second INSERT for the same identity is refused by the store.
/// </summary>
public class StudioClient
{
    public const string StateClaimed = "Claimed";
    public const string StateCreated = "Created";

    public string IdentityKey { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string State { get; set; } = StateClaimed;
    public string CorrelationId { get; set; } = string.Empty;
    public DateTime ClaimedUtc { get; set; }
}
