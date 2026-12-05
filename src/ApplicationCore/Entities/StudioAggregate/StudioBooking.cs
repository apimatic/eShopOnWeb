using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// One booking claim per (user, kind, target). The composite primary key is the claim.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public const string Booking = "Booking";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string Username { get; set; } = string.Empty;
    public string Kind { get; set; } = ClassKind;
    public string TargetKey { get; set; } = string.Empty;
    public string State { get; set; } = Booking;
    public string? ClientId { get; set; }
    public long? MindbodyBookingId { get; set; }
    public DateTime? StartUtc { get; set; }
    public string? ResultJson { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; }
}
