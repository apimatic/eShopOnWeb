using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity to its Mindbody client. The primary key (the normalised identity) is the claim
/// that makes client creation happen once per shopper.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Complete = "Complete";

    public string IdentityKey { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public DateTime LeaseUntilUtc { get; set; }
}
