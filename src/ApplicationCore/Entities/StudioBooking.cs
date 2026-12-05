using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A studio booking made through this app. Mindbody forgets a cancelled booking, so this record is what
/// tells "a booking I cancelled earlier" (a repeated cancel is still a success) from "a booking that was
/// never this shopper's" (refused).
/// </summary>
public class StudioBooking
{
    public const string KIND_CLASS = "class";
    public const string KIND_APPOINTMENT = "appointment";
    public const string STATUS_BOOKED = "booked";
    public const string STATUS_CANCELLED = "cancelled";

    /// <summary>"class" or "appointment"; with <see cref="MindbodyBookingId"/> it identifies the booking.</summary>
    public string Kind { get; set; } = KIND_CLASS;
    public long MindbodyBookingId { get; set; }
    public string UserId { get; set; } = "";
    public string Status { get; set; } = STATUS_BOOKED;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CancelledUtc { get; set; }
}
