using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// A durable, deterministic claim that stops a repeated request from reaching Mindbody twice.
/// </summary>
public class StudioBookingClaim : IAggregateRoot
{
    public string Id { get; set; } = string.Empty;
    public string? StudioBookingId { get; set; }
    public string Status { get; set; } = StudioBookingClaimStatuses.Pending;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public static class StudioBookingClaimStatuses
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";
}
