using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Link between an eShop identity and its studio (Mindbody) client. One row per eShop user name:
/// the primary key is the claim that makes client creation happen once.
/// </summary>
public class StudioClient
{
    public const string STATE_CREATING = "Creating";
    public const string STATE_READY = "Ready";

    public string UserName { get; set; } = string.Empty;
    /// <summary>The Mindbody client id (RSSID) chosen before the create call (NewId).</summary>
    public string MindbodyClientId { get; set; } = string.Empty;
    public string State { get; set; } = STATE_CREATING;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}
