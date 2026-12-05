using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity to its Mindbody client. The primary key (UserId) is the claim that makes
/// "create the client once" safe under concurrency.
/// </summary>
public class StudioClientLink
{
    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = StudioStates.Claimed;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
    public int Version { get; set; }
}
