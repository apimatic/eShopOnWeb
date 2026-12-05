using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Claim for one studio write (class booking, appointment booking, or a cancel). Primary key (UserId, Kind, TargetKey).
/// </summary>
public class StudioBooking
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";

    public const string KindClass = "class";
    public const string KindAppointment = "appointment";
    public const string KindClassCancel = "class-cancel";
    public const string KindAppointmentCancel = "appointment-cancel";

    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;
    [MaxLength(32)]
    public string Kind { get; set; } = string.Empty;
    [MaxLength(128)]
    public string TargetKey { get; set; } = string.Empty;
    [MaxLength(32)]
    public string Status { get; set; } = Pending;
    /// <summary>Visit id (class) or appointment id; what the shopper calls the booking id.</summary>
    [MaxLength(32)]
    public string MindbodyBookingId { get; set; } = string.Empty;
    public int ClassId { get; set; }
    [MaxLength(64)]
    public string ClientId { get; set; } = string.Empty;
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck, MaxLength(36)]
    public string Token { get; set; } = Guid.NewGuid().ToString("N");
}
