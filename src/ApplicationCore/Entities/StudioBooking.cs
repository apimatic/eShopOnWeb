using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>Ledger of bookings made through this app; also the claim that keeps one intent to one Mindbody write.</summary>
public class StudioBooking
{
    public const string Claimed = "Claimed";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    /// <summary>Deterministic key from user + thing booked (primary key).</summary>
    public string Key { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Kind { get; set; } = ClassKind;
    public string State { get; set; } = Claimed;
    public string MindbodyClientId { get; set; } = string.Empty;
    public long? MindbodyBookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public int Revision { get; set; }
}
