using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity. The primary key is the claim:
/// a second insert for the same shopper is refused by the store.
/// </summary>
public class StudioClient
{
    public const string Pending = "Pending";
    public const string Ready = "Ready";

    /// <summary>Normalised (upper-case) eShop user name.</summary>
    public string Id { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
