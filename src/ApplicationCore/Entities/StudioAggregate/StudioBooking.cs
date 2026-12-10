using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A studio booking made through this app. The primary key is the claim taken before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string KIND_CLASS = "class";
    public const string KIND_APPOINTMENT = "appointment";

    public const string STATE_CLAIMED = "Claimed";
    public const string STATE_BOOKED = "Booked";
    public const string STATE_UNKNOWN = "Unknown";
    public const string STATE_CANCELLING = "Cancelling";
    public const string STATE_CANCELLED = "Cancelled";

    public string Key { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = KIND_CLASS;
    /// <summary>Class id, or session type id for an appointment.</summary>
    public int TargetId { get; set; }
    public DateTime? StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public long? MindbodyBookingId { get; set; }
    public string State { get; set; } = STATE_CLAIMED;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}
