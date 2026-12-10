using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>Links an eShop identity to its Mindbody client. The primary key is the claim that makes client creation happen once.</summary>
public class StudioClientMapping
{
    public string UserId { get; set; } = string.Empty;
    /// <summary>Pending (claim taken, AddClient not settled) or Linked.</summary>
    public string State { get; set; } = StudioStates.Pending;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>A booking made through this application. The primary key (<see cref="BookingKey"/>) is the claim that stops a retried request double-booking.</summary>
public class StudioBooking
{
    public string BookingKey { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = StudioStates.Pending;
    /// <summary>Mindbody visit id (class) or appointment id (appointment).</summary>
    public long? MindbodyId { get; set; }
    public int TargetId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public bool Waitlisted { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>Claim taken before a cancellation is sent to Mindbody; the key is the booking key.</summary>
public class StudioCancelClaim
{
    public string BookingKey { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}

public static class StudioStates
{
    public const string Pending = "Pending";
    public const string Linked = "Linked";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";
}
