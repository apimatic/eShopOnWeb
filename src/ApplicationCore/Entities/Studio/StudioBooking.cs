using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// A booking made through this app. The primary key is a natural key, so a second attempt at the
/// same booking (a mobile retry) is refused by the store before it reaches Mindbody.
/// </summary>
public class StudioBooking
{
    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";

    public const string KIND_CLASS = "class";
    public const string KIND_APPOINTMENT = "appointment";

    public string BookingKey { get; set; } = string.Empty;
    public string Kind { get; set; } = KIND_CLASS;
    public string OwnerKey { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>Mindbody visit id (class) or appointment id.</summary>
    public long? MindbodyId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public Guid ClaimToken { get; set; } = Guid.NewGuid();
}
