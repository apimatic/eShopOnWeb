using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// The studio (Mindbody) client of an eShop user. The primary key (UserId) is the claim that keeps a
/// find-or-create from creating two clients.
/// </summary>
public class StudioClient
{
    public string UserId { get; set; } = string.Empty;
    public string Status { get; set; } = StudioStatus.Pending;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A booking made through this app; the primary key is the claim that keeps one request from booking twice.
/// </summary>
public class StudioBooking
{
    /// <summary>class:{userId}:{classId} or appt:{userId}:{locationId}:{sessionTypeId}:{startUtc}</summary>
    public string ClaimKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Status { get; set; } = StudioStatus.Pending;
    public string? MindbodyClientId { get; set; }
    public long? ProviderBookingId { get; set; }
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A cancel request, keyed by {kind}:{providerBookingId}.</summary>
public class StudioCancel
{
    public string CancelKey { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Status { get; set; } = StudioStatus.Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioStatus
{
    public const string Pending = "Pending";
    public const string Unknown = "Unknown";
    public const string Ready = "Ready";
    public const string Booked = "Booked";
    public const string Done = "Done";
}
