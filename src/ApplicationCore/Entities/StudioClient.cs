using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Maps an eShop identity (the JWT name) to its studio (Mindbody) client. One row per shopper;
/// the primary key is the claim that makes sure a client is created only once.
/// </summary>
public class StudioClient
{
    public const string CREATING = "Creating";
    public const string CREATED = "Created";

    public string Username { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public string Status { get; set; } = CREATING;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
