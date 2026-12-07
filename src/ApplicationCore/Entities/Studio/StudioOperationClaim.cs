using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// A durable claim taken before a Mindbody write, so a caller retry cannot
/// produce a second provider write. The claim key is deterministic.
/// </summary>
public class StudioOperationClaim : IAggregateRoot
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string Status { get; set; } = ClaimStatus.InProgress;
    public string? BookingId { get; set; }
    public long? ProviderId { get; set; }
    public string? Reference { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class ClaimStatus
{
    public const string InProgress = "InProgress";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";
}
