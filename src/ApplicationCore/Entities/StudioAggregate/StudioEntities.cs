using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioClaimStatus
{
    public const string Pending = "Pending";
    public const string Ready = "Ready";
    public const string Settled = "Settled";
}

/// <summary>Links an eShop identity to its single Mindbody client. The primary key is the claim.</summary>
public class StudioClientLink
{
    public string ShopperKey { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public string? MindbodyClientId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Claim for one booking (client, kind, target). The primary key refuses a second claim.</summary>
public class StudioBookingClaim
{
    public string ClientId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public long? BookingId { get; set; }
    public int? ClassId { get; set; }
    public string? StartTime { get; set; }
    public string? EndTime { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Claim for one cancellation (kind, booking). Also remembers who owned the booking.</summary>
public class StudioCancelClaim
{
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public string OwnerClientId { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
