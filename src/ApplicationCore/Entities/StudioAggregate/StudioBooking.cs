using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Claim and record of one studio booking. The primary key is derived from what is booked
/// (client + class, or client + session type + location + start), so a second request for the same
/// booking is refused by the store before it reaches Mindbody.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public const string Pending = "Pending";
    public const string Confirmed = "Confirmed";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = ClassKind;
    public string MindbodyClientId { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public long? MindbodyBookingId { get; set; }
    public string PartnerExternalId { get; set; } = string.Empty;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public int Version { get; set; }
}
