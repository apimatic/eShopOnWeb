using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one booking, made before Mindbody is called. The primary key is derived from what the
/// booking is for, so a repeated or concurrent request meets the existing row instead of booking twice.
/// </summary>
public class StudioBooking
{
    public const string CLAIMED = "Claimed";
    public const string BOOKED = "Booked";
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";

    public const string KIND_CLASS = "class";
    public const string KIND_APPOINTMENT = "appointment";

    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = KIND_CLASS;
    public string Username { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Class id, or session type id for an appointment.</summary>
    public int RefId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>Site-local wall-clock start (no offset), as Mindbody reports it.</summary>
    public DateTime StartLocal { get; set; }
    public DateTime EndLocal { get; set; }
    /// <summary>Visit id (class) or appointment id (appointment) once Mindbody has accepted the booking.</summary>
    public long? BookingId { get; set; }
    public string State { get; set; } = CLAIMED;
    public int Version { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
