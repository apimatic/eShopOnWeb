using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A booking claim. The primary key (<see cref="ClaimKey"/>) is derived from what is booked, so the
/// same request arriving twice collides in the store before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";

    public string ClaimKey { get; set; } = string.Empty;
    public Guid BookingId { get; set; }
    /// <summary>Normalised eShop user name owning the booking.</summary>
    public string Buyer { get; set; } = string.Empty;
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = "class";
    public string Status { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public int? ClassId { get; set; }
    public long? MindbodyId { get; set; }
    public int? LocationId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
