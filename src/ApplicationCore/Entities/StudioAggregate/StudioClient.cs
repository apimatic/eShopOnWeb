using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Link between an eShop user and the studio client (Mindbody) created for them. The row is the claim
/// that guarantees a client is created only once per user.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public string? MindbodyClientId { get; set; }
    public string Email { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}

/// <summary>A booking made through this app (class visit or appointment); the row is also the duplicate-claim.</summary>
public class StudioBooking
{
    /// <summary>Deterministic claim key (primary key).</summary>
    public string ClaimKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty; // "class" | "appt"
    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public long? MindbodyBookingId { get; set; }
    public int TargetId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>Claim for cancelling a booking; primary key makes a second cancel attempt detectable.</summary>
public class StudioCancellation
{
    public string BookingKey { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public DateTime CreatedUtc { get; set; }
}

public static class StudioClaimStatus
{
    public const string Pending = "Pending";
    public const string Done = "Done";
}
