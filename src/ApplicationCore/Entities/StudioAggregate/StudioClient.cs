using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>The studio (Mindbody) client created once for an eShop identity.</summary>
public class StudioClient
{
    public string UserId { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; }
}
