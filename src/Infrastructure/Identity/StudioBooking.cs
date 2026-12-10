using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// The application's record of a studio booking made through it. The composite primary key (user, kind, target) is the
/// claim that stops a second identical booking reaching Mindbody; <see cref="BookingId"/> is what the apps see.
/// </summary>
public class StudioBooking
{
    public const string CLASS = "Class";
    public const string APPOINTMENT = "Appointment";

    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";

    public string UserId { get; set; } = string.Empty;
    public string Kind { get; set; } = CLASS;
    public string TargetKey { get; set; } = string.Empty;
    public Guid BookingId { get; set; } = Guid.NewGuid();
    public string State { get; set; } = PENDING;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Visit id (class) or appointment id.</summary>
    public long? MindbodyId { get; set; }
    public int? ClassId { get; set; }
    public long? StaffId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartUtc { get; set; }
    public DateTimeOffset? EndUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Concurrency token: every state change is a conditional update on it.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();
}
