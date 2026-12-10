using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Maps an eShop identity to its Mindbody studio client. The primary key (the Identity user id) is the
/// claim that makes sure a client is created once per shopper.
/// </summary>
public class StudioClient
{
    public const string PENDING = "Pending";
    public const string ACTIVE = "Active";

    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public int HomeLocationId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    /// <summary>Mindbody Client.Id; empty until the client has been created.</summary>
    public string MindbodyClientId { get; set; } = string.Empty;
    public long MindbodyUniqueId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
