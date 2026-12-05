using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// A studio booking made through this application: the duplicate claim (primary key) and the
/// ownership record used when the shopper cancels.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";
    public const string UnknownCancel = "UnknownCancel";

    /// <summary>Deterministic claim key, e.g. class:{user}:{classId}.</summary>
    public string ClaimKey { get; set; } = string.Empty;
    public string BookingId { get; set; } = Guid.NewGuid().ToString("N");
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public string State { get; set; } = Pending;
    public int Version { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
