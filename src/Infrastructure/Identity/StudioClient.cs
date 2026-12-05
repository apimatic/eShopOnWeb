using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Link between an eShop identity (user name) and its Mindbody client. The primary key is the claim
/// that makes onboarding happen once per shopper.
/// </summary>
public class StudioClient
{
    public const string Pending = "Pending";
    public const string Created = "Created";
    public const string Unknown = "Unknown";

    public string UserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public string State { get; set; } = Pending;
    public int Version { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
