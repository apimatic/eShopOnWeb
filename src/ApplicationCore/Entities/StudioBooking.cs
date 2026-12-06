using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A shopper's place in a studio class or one-to-one session. The composite primary key
/// (UserName, Kind, TargetKey) is the claim taken before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";

    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Mindbody's id: Visit.Id for classes, Appointment.Id for appointments.</summary>
    public long? BookingId { get; set; }
    public int? ClassId { get; set; }
    public DateTime? StartLocal { get; set; }
    public DateTime? EndLocal { get; set; }
    public long? StaffId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; }
}
