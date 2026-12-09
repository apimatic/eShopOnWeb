using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An insert-or-fail claim on one studio write (a booking, a cancellation, a client creation).
/// The primary key is the claim key, so two identical requests cannot both own it.
/// </summary>
public class StudioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string State { get; set; } = StudioClaimStates.InProgress;
    /// <summary>The booking id the claim produced, so a cancellation can release the booking claim.</summary>
    public string? BookingId { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public static class StudioClaimStates
{
    public const string InProgress = "InProgress";
    public const string Succeeded = "Succeeded";
    /// <summary>The write may have happened; the next identical request settles it by re-reading Mindbody.</summary>
    public const string Unknown = "Unknown";
}
