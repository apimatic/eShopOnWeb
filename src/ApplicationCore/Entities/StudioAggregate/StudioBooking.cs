using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A shopper's place in a class or one-to-one session. The primary key
/// (BuyerName, Kind, RefKey) is the claim taken before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string CLASS = "Class";
    public const string APPOINTMENT = "Appointment";

    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";
    public const string CANCELLED = "Cancelled";

    public string BuyerName { get; set; } = string.Empty;
    public string Kind { get; set; } = CLASS;
    /// <summary>Class id, or "{sessionTypeId}:{startUtcTicks}" for an appointment.</summary>
    public string RefKey { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Mindbody visit id (class) or appointment id; null until the booking is confirmed.</summary>
    public long? BookingId { get; set; }
    public int? MindbodyClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public string State { get; set; } = PENDING;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
