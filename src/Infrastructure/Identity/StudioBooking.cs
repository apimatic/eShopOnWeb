using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>A studio booking. (AppUserId, Kind, TargetKey) is the key that stops a repeated request booking twice.</summary>
public class StudioBooking
{
    public string AppUserId { get; set; } = string.Empty;
    public string Kind { get; set; } = StudioBookingKind.Class;
    public string TargetKey { get; set; } = string.Empty;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string State { get; set; } = StudioBookingState.Pending;
    /// <summary>Rotated on every state change; the store refuses a second writer holding the old value.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();
    public string? MindbodyClientId { get; set; }
    public int? ClassId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public string? BookedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class StudioBookingKind
{
    public const string Class = "Class";
    public const string Appointment = "Appointment";
}

public static class StudioBookingState
{
    public const string Pending = "Pending";
    public const string Confirmed = "Confirmed";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string Failed = "Failed";
}
