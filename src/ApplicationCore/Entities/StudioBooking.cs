using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A studio booking made through this API. The primary key (BookingKey) is the claim that keeps
/// the same booking from reaching Mindbody twice.
/// </summary>
public class StudioBooking
{
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public string BookingKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public string? StaffName { get; set; }
    public string? Name { get; set; }
    /// <summary>Site-local wall clock start, ISO (no offset).</summary>
    public string StartLocal { get; set; } = string.Empty;
    public string EndLocal { get; set; } = string.Empty;
    /// <summary>Offset-carrying ISO start/end as returned to the app.</summary>
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public long? MindbodyBookingId { get; set; }
    public string Status { get; set; } = Pending;
    public int Generation { get; set; }
    public Guid Reference { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
