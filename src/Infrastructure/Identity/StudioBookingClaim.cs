using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Claim for one booking (and its later cancellation). Primary key (Kind, UserKey, TargetKey) is the claim.
/// </summary>
public class StudioBookingClaim
{
    /// <summary>class | appointment</summary>
    public string Kind { get; set; } = string.Empty;
    public string UserKey { get; set; } = string.Empty;
    /// <summary>class id, or sessionTypeId:locationId:startUtcTicks for an appointment</summary>
    public string TargetKey { get; set; } = string.Empty;
    /// <summary>Pending | Done | Cancelling | Cancelled</summary>
    public string State { get; set; } = "Pending";
    public long? BookingId { get; set; }
    public string? MindbodyClientId { get; set; }
    public string? ResultJson { get; set; }
    public bool Unknown { get; set; }
    public int Version { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
