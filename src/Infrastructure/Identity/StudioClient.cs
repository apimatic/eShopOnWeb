using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>Maps an eShop user to their Mindbody client. The primary key is the claim that makes creation happen once.</summary>
public class StudioClient
{
    public string AppUserId { get; set; } = string.Empty;
    public string State { get; set; } = StudioClientState.Pending;
    public Guid Version { get; set; } = Guid.NewGuid();
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int HomeLocationId { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public static class StudioClientState
{
    public const string Pending = "Pending";
    public const string Active = "Active";
}
