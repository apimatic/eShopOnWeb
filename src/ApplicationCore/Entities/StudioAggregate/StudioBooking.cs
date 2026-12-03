using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A shopper's booking in a class or an appointment. The primary key (BuyerId, Kind, Target) is the claim that
/// stops the same place being booked twice; it is inserted before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "Class";
    public const string AppointmentKind = "Appointment";

    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string BuyerId { get; set; } = string.Empty;
    public string Kind { get; set; } = ClassKind;
    /// <summary>"c{classId}" for a class, "a{sessionTypeId}:{startUtcTicks}" for an appointment.</summary>
    public string Target { get; set; } = string.Empty;
    public long? BookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public Guid Claim { get; set; } = Guid.NewGuid();
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; }
}
