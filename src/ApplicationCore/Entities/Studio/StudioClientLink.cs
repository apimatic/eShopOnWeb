using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// Links an eShop identity (the JWT name claim, upper-cased) to its studio (Mindbody) client.
/// The primary key is the claim that makes "created once" hold under concurrency.
/// </summary>
public class StudioClientLink
{
    public const string PENDING = "Pending";
    public const string COMPLETE = "Complete";

    public string IdentityKey { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public string State { get; set; } = PENDING;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
