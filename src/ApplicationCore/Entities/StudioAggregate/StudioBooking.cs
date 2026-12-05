using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A booking made through the app. The primary key is derived from what is booked, so a repeated
/// request lands on the same row.
/// </summary>
public class StudioBooking
{
    public string BookingKey { get; set; } = string.Empty;
    public string ShopperName { get; set; } = string.Empty;
    public string Kind { get; set; } = StudioBookingKind.Class;
    public string Status { get; set; } = StudioBookingStatus.Pending;
    public long? MindbodyBookingId { get; set; }
    public int? ClassId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioBookingKind
{
    public const string Class = "class";
    public const string Appointment = "appointment";
}

public static class StudioBookingStatus
{
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
}
