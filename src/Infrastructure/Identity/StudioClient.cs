using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Links an eShop user to its Mindbody client. The user name is the primary key, so the store itself
/// refuses a second "create" for the same shopper.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = StudioClientStates.Creating;
    public string? MindbodyClientId { get; set; }
    public int? HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioClientStates
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";
}
