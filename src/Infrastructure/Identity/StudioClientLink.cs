using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Links an eShop user to the studio client created for them in Mindbody. The primary key (the user id) is the claim
/// that makes sure the client is created once.
/// </summary>
public class StudioClientLink
{
    public const string PENDING = "Pending";
    public const string LINKED = "Linked";

    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    /// <summary>Deterministic client key sent to Mindbody as NewId; used to find the client again after an unknown outcome.</summary>
    public string NewId { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
