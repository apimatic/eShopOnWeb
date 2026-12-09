using System;

namespace Microsoft.eShopWeb.Infrastructure.Data.Studio;

/// <summary>
/// Links an eShop identity (by user name) to its Mindbody client. Created once, at the first booking.
/// </summary>
public class StudioClientLink
{
    public string UserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; }
}
