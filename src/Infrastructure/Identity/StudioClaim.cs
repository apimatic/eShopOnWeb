using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// A durable claim on a studio write (client creation, booking, cancellation). The primary key refuses a second
/// claim for the same operation, so a retried request can never reach the studio twice.
/// </summary>
public class StudioClaim
{
    public const int KeyMaxLength = 300;

    public string Key { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    /// <summary>InFlight or Done.</summary>
    public string Status { get; set; } = StudioClaimStatus.InFlight;
    /// <summary>Studio-side reference once known: client id, visit id or appointment id.</summary>
    public string? ProviderRef { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioClaimStatus
{
    public const string InFlight = "InFlight";
    public const string Done = "Done";
}
