using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioStates
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Unknown = "Unknown";
}

public static class StudioClaimKinds
{
    public const string ClassBooking = "class";
    public const string AppointmentBooking = "appt";
    public const string ClassCancel = "cancel-class";
    public const string AppointmentCancel = "cancel-appt";
}

/// <summary>
/// A claim on one studio write. The primary key is the deterministic claim key, so the second caller of the same
/// write is refused by the store before it reaches Mindbody. A settled booking claim doubles as the booking record.
/// </summary>
public class StudioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    /// <summary>The eShop username that owns the booking (from the JWT).</summary>
    public string Username { get; set; } = string.Empty;
    public string State { get; set; } = StudioStates.Pending;
    public DateTime StartedUtc { get; set; }
    public DateTime? UpdatedUtc { get; set; }
    /// <summary>Mindbody Visit.Id (class) or Appointment.Id (appointment).</summary>
    public long? BookingId { get; set; }
    public string? MindbodyClientId { get; set; }
    public int? ClassId { get; set; }
    /// <summary>Reference sent to Mindbody (appointments) so the write can be found again.</summary>
    public string? Reference { get; set; }
    /// <summary>Start of the booked class/appointment, UTC, so reconciliation can narrow its re-read.</summary>
    public DateTime? StartUtc { get; set; }
    /// <summary>The response returned to the caller, replayed for a repeated request.</summary>
    public string? ResponseJson { get; set; }
}
