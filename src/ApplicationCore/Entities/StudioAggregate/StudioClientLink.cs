using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (by normalised user name) to its Mindbody client. The primary key doubles as the claim
/// that makes client creation happen once, however many requests race.
/// </summary>
public class StudioClientLink
{
    public const string PENDING = "Pending";
    public const string LINKED = "Linked";

    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int? HomeLocationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
