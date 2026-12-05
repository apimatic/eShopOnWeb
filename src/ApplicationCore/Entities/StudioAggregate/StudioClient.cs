using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity (JWT name) to its Mindbody client. The primary key is the claim:
/// a second insert for the same user is refused by the store.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";

    public string Username { get; set; } = string.Empty;
    public string State { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; }
}
