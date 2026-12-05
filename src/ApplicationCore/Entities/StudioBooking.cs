using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A booking this application placed in Mindbody for a shopper. (Username, BookingKey) is the primary key,
/// so the store refuses a second claim for the same place; BookingId is what the mobile app sees.
/// </summary>
public class StudioBooking
{
    public const string Claimed = "Claimed";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";

    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public string Username { get; set; } = string.Empty;
    public string BookingKey { get; set; } = string.Empty;
    public Guid BookingId { get; set; }
    public string Kind { get; set; } = KindClass;
    public string Status { get; set; } = Claimed;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    /// <summary>Start as site-local wall clock time (no offset).</summary>
    public DateTime StartLocal { get; set; }
    public DateTime EndLocal { get; set; }
    public int Version { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
