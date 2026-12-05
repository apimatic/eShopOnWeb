using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>Link between an eShop identity (user name) and its Mindbody client. The row is also the claim for creating that client.</summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Linked = "Linked";
    public const string Unknown = "Unknown";

    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = Creating;
    /// <summary>Our reference sent to Mindbody as the client's NewId (RSSID).</summary>
    public string NewId { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
