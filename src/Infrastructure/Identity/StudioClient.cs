using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>Links an eShop identity (JWT username) to its Mindbody client. The primary key is the claim that makes client creation happen once.</summary>
public class StudioClient
{
    public string Username { get; set; } = string.Empty;
    /// <summary>Deterministic Mindbody NewId sent on creation, so a lost response can be re-read.</summary>
    public string NewId { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    /// <summary>Creating | Ready</summary>
    public string State { get; set; } = StudioClientStates.Creating;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public int Version { get; set; }
}

public static class StudioClientStates
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";
}
