using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>A booking made through this API. The composite primary key is the claim taken before the Mindbody call.</summary>
public class StudioBooking
{
    /// <summary>"class" or "appointment"</summary>
    public string Kind { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    /// <summary>classId, or sessionTypeId:staffId:startUtcTicks for appointments.</summary>
    public string TargetKey { get; set; } = string.Empty;
    public long? BookingId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Booking | Booked | Cancelling | Cancelled</summary>
    public string State { get; set; } = StudioBookingStates.Booking;
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset EndUtc { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public int Version { get; set; }
}

public static class StudioBookingStates
{
    public const string Booking = "Booking";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
}
