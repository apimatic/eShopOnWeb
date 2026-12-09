using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Maps an eShop identity (JWT name) to the studio's Mindbody client. Created once, on the first booking.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public long? MindbodyUniqueId { get; set; }
    public DateTime CreatedUtc { get; set; }
}
