using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// The app's own record of a studio booking. The composite primary key (user, kind, key) is the claim
/// that stops a retried or doubled request from reaching the studio twice.
/// </summary>
public class StudioBooking
{
    public string UserId { get; set; } = string.Empty;
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    /// <summary>Class id, or "sessionTypeId|locationId|utc start" for an appointment.</summary>
    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = StudioBookingStates.Booking;
    public long? BookingId { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public DateTimeOffset? StartUtc { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}

public static class StudioBookingStates
{
    public const string Booking = "Booking";       // claimed, call to the studio in flight
    public const string Booked = "Booked";
    public const string Unknown = "Unknown";       // the studio may or may not have acted
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string Failed = "Failed";         // the studio refused; may be claimed again
}

public static class StudioBookingKinds
{
    public const string Class = "class";
    public const string Appointment = "appointment";
}
