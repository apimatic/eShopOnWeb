using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Ledger of the bookings the app made in Mindbody. The composite primary key is the claim
/// (kind, shopper, target) that stops a retried request from booking twice, and it is also the
/// proof of ownership used when a shopper cancels.
/// </summary>
public class StudioBooking
{
    public const string CLASS = "class";
    public const string APPOINTMENT = "appointment";

    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";

    public string Kind { get; set; } = CLASS;
    public string UserName { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string Status { get; set; } = PENDING;

    /// <summary>Mindbody visit id (class) or appointment id.</summary>
    public long? MindbodyId { get; set; }
    public string? PartnerExternalId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}
