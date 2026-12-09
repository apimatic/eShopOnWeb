using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Maps an eShop shopper to their Mindbody client. The primary key is the claim that makes
/// "created once" hold under concurrent and repeated requests.
/// </summary>
public class StudioClient
{
    public const string CREATING = "Creating";
    public const string READY = "Ready";

    public string ShopperKey { get; set; } = string.Empty;
    public string State { get; set; } = CREATING;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
