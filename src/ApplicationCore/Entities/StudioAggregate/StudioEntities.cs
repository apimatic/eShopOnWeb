using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioClaimStatus
{
    public const string Claimed = "Claimed";
    public const string Done = "Done";
    public const string Cancelled = "Cancelled";
}

public static class StudioBookingKind
{
    public const string Class = "class";
    public const string Appointment = "appointment";
}

/// <summary>An eShop identity mapped to its (single) Mindbody client. Primary key = UserName, which is the claim.</summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Claimed;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>A booking made through this app. Primary key (Kind, UserName, NaturalKey) is the claim.</summary>
public class StudioBooking
{
    public string Kind { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string NaturalKey { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Claimed;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? MindbodyBookingId { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>A cancel in flight or done. Primary key (Kind, MindbodyBookingId) is the claim.</summary>
public class StudioCancelClaim
{
    public string Kind { get; set; } = string.Empty;
    public long MindbodyBookingId { get; set; }
    public string Status { get; set; } = StudioClaimStatus.Claimed;
    public DateTime UpdatedUtc { get; set; }
}
