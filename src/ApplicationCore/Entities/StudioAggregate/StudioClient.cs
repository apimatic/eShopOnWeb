using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity user to a Mindbody client. The primary key (the Identity user id) is the claim
/// that makes sure the client is created once, even when two requests race.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Active = "Active";

    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
    public Guid Version { get; set; } = Guid.NewGuid();
}
