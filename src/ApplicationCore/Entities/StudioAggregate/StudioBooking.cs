using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A studio booking made through this app. The composite key is the claim: two callers asking for the
/// same (owner, kind, target, generation) cannot both insert it. A cancelled booking can be booked
/// again by claiming the next generation.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "Class";
    public const string KindAppointment = "Appointment";

    public const string Booking = "Booking";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string OwnerKey { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    public string TargetKey { get; set; } = string.Empty;
    public int Generation { get; set; }

    public string Status { get; set; } = Booking;
    public long? BookingId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public string Reference { get; set; } = Guid.NewGuid().ToString("N");
    public string? CreatedBy { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public int Version { get; set; }
}
