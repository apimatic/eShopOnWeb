using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// A booking made through this application. The primary key is the claim that stops a retried request
/// from booking twice: <c>class:{userId}:{classId}</c> or <c>appointment:{userId}:{sessionTypeId}:{startUtc}</c>.
/// </summary>
public class StudioBooking
{
    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";

    public const string KIND_CLASS = "class";
    public const string KIND_APPOINTMENT = "appointment";

    public string ClaimKey { get; set; } = string.Empty;
    public string Kind { get; set; } = KIND_CLASS;
    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    /// <summary>Mindbody visit id (classes) or appointment id (appointments); 0 until known.</summary>
    public long MindbodyId { get; set; }
    public int ClassId { get; set; }
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Public booking id handed to the app (stable, unguessable).</summary>
    public Guid BookingId { get; set; } = Guid.NewGuid();
}
