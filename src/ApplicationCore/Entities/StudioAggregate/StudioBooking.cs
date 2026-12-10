using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public enum StudioBookingKind { Class = 0, Appointment = 1 }
public enum StudioBookingState { Pending = 0, Confirmed = 1, Cancelled = 2 }

/// <summary>
/// One booking claim. The primary key is derived from what is being booked, so repeating the same
/// request cannot reach Mindbody twice.
/// </summary>
public class StudioBooking
{
    public string ClaimKey { get; set; } = string.Empty;
    public string ShopperKey { get; set; } = string.Empty;
    public StudioBookingKind Kind { get; set; }
    public StudioBookingState State { get; set; }
    public long? MindbodyBookingId { get; set; }
    public int? ClassId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; }
}
