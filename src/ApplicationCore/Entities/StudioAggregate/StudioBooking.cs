using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A booking made through this application. Inserted (state Booking) before the studio is called;
/// the key (user, kind, reference) refuses a second identical booking.
/// </summary>
public class StudioBooking
{
    public string BuyerUserName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty; // "class" | "appointment"
    public string ProviderRef { get; set; } = string.Empty; // class id, or "sessionType|staff|startUtc"
    public StudioBookingState State { get; set; }
    public long? MindbodyBookingId { get; set; } // visit id / appointment id
    public string? MindbodyClientId { get; set; }
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public enum StudioBookingState { Booking = 0, Booked = 1 }
