using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Ledger row linking an eShop identity to its Mindbody client. The primary key is the claim:
/// the first request to insert it owns creation of the client at the provider.
/// </summary>
public class StudioClient
{
    public const string PENDING = "Pending";
    public const string READY = "Ready";

    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public string? ProviderClientId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
