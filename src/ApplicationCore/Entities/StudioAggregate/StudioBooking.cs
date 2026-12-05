using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A booking made through this app. The primary key is the claim taken before Mindbody is called, so a
/// repeated request cannot book twice.
/// </summary>
public class StudioBooking
{
    public string Key { get; set; } = string.Empty;        // primary key: class:{email}:{classId} / appt:{email}:{sessionType}:{startUtc}
    public string Kind { get; set; } = string.Empty;       // class | appointment
    public string Owner { get; set; } = string.Empty;      // normalised e-mail of the shopper
    public string MindbodyClientId { get; set; } = string.Empty;
    public int MindbodyClassId { get; set; }               // class id, or session type id for appointments
    public long? BookingId { get; set; }                   // Visit.Id / Appointment.Id once known
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public string Status { get; set; } = StudioBookingStatus.Pending;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioBookingStatus
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
}
