using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Link between an eShop identity and its Mindbody client. The primary key (the normalised identity) is the claim
/// that stops two requests from creating the same client twice.
/// </summary>
public class StudioClient
{
    public const string Pending = "Pending";
    public const string Active = "Active";

    public string OwnerIdentity { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public int? HomeLocationId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset AttemptStartedUtc { get; set; }
    public int Version { get; set; }
}
