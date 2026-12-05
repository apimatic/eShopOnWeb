using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (normalised e-mail) to its Mindbody client. The row is the claim that makes
/// "create the studio client once" safe under retries: the primary key refuses a second claim.
/// </summary>
public class StudioClient
{
    public string Email { get; set; } = string.Empty;      // primary key
    public string? MindbodyClientId { get; set; }
    public string Status { get; set; } = StudioClientStatus.Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioClientStatus
{
    public const string Pending = "Pending";
    public const string Active = "Active";
}
