using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one booking (primary key = deterministic booking key) and, once Mindbody has answered, the
/// record of it. The primary key refuses a second claim for the same shopper and class/session.
/// </summary>
public class StudioBooking
{
    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";
    /// <summary>The write may or may not have reached Mindbody; settled by re-reading on the next request.</summary>
    public const string UNKNOWN = "Unknown";

    public const string KIND_CLASS = "class";
    public const string KIND_APPOINTMENT = "appointment";

    public string Key { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = KIND_CLASS;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public string PartnerReference { get; set; } = string.Empty;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public string Status { get; set; } = PENDING;
    public long? MindbodyBookingId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
