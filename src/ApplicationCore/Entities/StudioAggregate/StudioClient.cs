using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity.
/// The primary key (the eShop user name) is the claim that stops a second creation.
/// </summary>
public class StudioClient
{
    public string ShopperName { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClientStatus.Pending;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioClientStatus
{
    public const string Pending = "Pending";
    public const string Active = "Active";
}
