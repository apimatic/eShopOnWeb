using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity. The row is the claim that stops
/// a second caller from creating the same client.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";

    /// <summary>Normalized (upper-case) eShop user name, taken from the JWT.</summary>
    public string UserKey { get; set; } = string.Empty;
    public string Status { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string Email { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Concurrency token, incremented on every update.</summary>
    public int Version { get; set; }
}
