using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A booking (or a cancellation) claimed before the studio is called. The primary key
/// is refused for a second claimant, so the studio sees one call per booking.
/// </summary>
public class StudioBookingClaim
{
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";
    public const string KindCancel = "cancel";

    public const string Pending = "Pending";
    public const string Settled = "Settled";
    public const string Unknown = "Unknown";
    public const string Cancelled = "Cancelled";

    public string ClaimKey { get; set; } = string.Empty;
    public Guid BookingId { get; set; }
    public string Kind { get; set; } = KindClass;
    public string UserKey { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public int TargetId { get; set; }          // class id, or session type id for appointments
    public long? VisitId { get; set; }
    public int? WaitlistEntryId { get; set; }
    public long? AppointmentId { get; set; }
    public bool Waitlisted { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
