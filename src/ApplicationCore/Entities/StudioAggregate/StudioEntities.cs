using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>One row per shopper: the claim that guarantees the Mindbody client is created once.</summary>
public class StudioClient
{
    public string Identity { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Claim for a booking a shopper (or an admin for a shopper) is placing.</summary>
public class StudioBooking
{
    public string Identity { get; set; } = string.Empty;
    /// <summary>"class" or "appt".</summary>
    public string Kind { get; set; } = string.Empty;
    /// <summary>Class id, or "locationId|sessionTypeId|startUtcTicks" for appointments.</summary>
    public string Reference { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public long? BookingId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Claim for a cancellation so repeated DELETEs succeed.</summary>
public class StudioCancellation
{
    public string Identity { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioClaimStatus
{
    public const string Pending = "Pending";
    public const string Done = "Done";
}
