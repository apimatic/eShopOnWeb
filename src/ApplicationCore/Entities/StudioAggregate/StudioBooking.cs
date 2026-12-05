using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A booking made through this application. The key is the claim that makes a booking
/// request duplicate-safe; the row also records who owns the booking.
/// </summary>
public class StudioBooking
{
    public const string CLAIMED = "Claimed";
    public const string BOOKED = "Booked";
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";

    public const string CLASS = "Class";
    public const string APPOINTMENT = "Appointment";

    public string BookingKey { get; set; } = string.Empty;
    public string Kind { get; set; } = CLASS;
    public string UserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public string? ProviderBookingId { get; set; }
    public DateTime? StartUtc { get; set; }
    public string? ResultJson { get; set; }
    /// <summary>Claimed, Booked, Cancelling or Cancelled.</summary>
    public string Status { get; set; } = CLAIMED;
    /// <summary>Concurrency token: every status transition is a conditional update on this value.</summary>
    public string Version { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
