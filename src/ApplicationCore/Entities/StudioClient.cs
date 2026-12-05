using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links an eShop identity (the shopper's user name) to the client record the studio keeps in Mindbody.
/// The user name is the primary key, so the store itself refuses a second claim for the same shopper.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Created = "Created";
    public const string Unknown = "Unknown";

    public string Username { get; set; } = string.Empty;
    public string Status { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
