using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links an eShop identity (user name) to its studio client. The primary key is the claim that makes
/// "create the studio client once" hold under concurrent and retried requests.
/// </summary>
public class StudioClient
{
    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = StudioClientStates.Creating;
    public string? ClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}

public static class StudioClientStates
{
    public const string Creating = "Creating";
    public const string Created = "Created";
}
