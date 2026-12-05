using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// The ledger of bookings made through this application. The primary key is derived from what the booking is
/// for, so the store refuses a second claim for the same client and class / slot before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public string Key { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public StudioBookingKind Kind { get; set; }
    public StudioBookingState State { get; set; } = StudioBookingState.Pending;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Visit id (class) or appointment id (appointment) once Mindbody has accepted the booking.</summary>
    public long? MindbodyBookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public bool Waitlisted { get; set; }
    /// <summary>The reference sent as PartnerExternalId (appointments); used to find the booking again.</summary>
    public string? Reference { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}

public enum StudioBookingKind
{
    Class = 0,
    Appointment = 1
}

public enum StudioBookingState
{
    Pending = 0,
    Booked = 1,
    Cancelling = 2,
    Cancelled = 3,
    Unknown = 4
}
