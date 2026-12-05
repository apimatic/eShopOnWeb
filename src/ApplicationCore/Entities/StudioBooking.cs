using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A booking this application placed with Mindbody. The primary key (<see cref="BookingKey"/>) is the claim made
/// before Mindbody is called, so a second request for the same booking is stopped before it reaches the studio.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "Class";
    public const string KindAppointment = "Appointment";

    public const string Pending = "Pending";
    public const string Confirmed = "Confirmed";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string BookingKey { get; set; } = string.Empty;
    public string OwnerIdentity { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    public string State { get; set; } = Pending;
    public string MindbodyClientId { get; set; } = string.Empty;
    public long? MindbodyId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset EndUtc { get; set; }
    public DateTimeOffset AttemptStartedUtc { get; set; }
    public int Version { get; set; }
}
