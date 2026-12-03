using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Link between an eShop identity and its studio (Mindbody) client. The row is also the claim that
/// guarantees the studio client is created once: its primary key is the eShop user name.
/// </summary>
public class StudioClient
{
    public const string Pending = "Pending";
    public const string Created = "Created";

    public string UserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public string Status { get; set; } = Pending;
    public DateTime CreatedUtc { get; set; }
}
