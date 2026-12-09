using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An application-side claim on a booking or cancellation, taken before Mindbody is called, so a resent
/// request never reaches Mindbody twice. The composite primary key refuses the second claim.
/// </summary>
public class StudioBooking
{
    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";
    public const string UNKNOWN = "Unknown";
    public const string RELEASED = "Released";

    public const string KIND_CLASS = "class";
    public const string KIND_APPOINTMENT = "appointment";
    public const string KIND_CLASS_CANCEL = "class-cancel";
    public const string KIND_APPOINTMENT_CANCEL = "appointment-cancel";

    public string ShopperKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public long? MindbodyBookingId { get; set; }
    public DateTime? StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}
