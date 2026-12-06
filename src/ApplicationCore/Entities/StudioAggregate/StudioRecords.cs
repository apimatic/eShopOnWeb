using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioClaimStatus
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";
    public const string Cancelled = "Cancelled";
}

/// <summary>Links an eShop identity (JWT user name) to its studio (Mindbody) client. The primary key is the claim.</summary>
public class StudioClientLink
{
    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public string? MindbodyClientId { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

/// <summary>A booking made through the app. The composite primary key (user, kind, key) is the claim.</summary>
public class StudioBooking
{
    public string UserName { get; set; } = string.Empty;
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    /// <summary>The class id, or "sessionTypeId|start instant (UTC)" for an appointment.</summary>
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public long? MindbodyBookingId { get; set; }
    public string? MindbodyClientId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

/// <summary>A cancellation claim; the primary key (kind, booking id) is the claim.</summary>
public class StudioCancellation
{
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public DateTimeOffset UpdatedUtc { get; set; }
}
