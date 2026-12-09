using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// States shared by the studio claim rows. A row is a claim that outlives the request and the process:
/// its primary key is what makes "insert" fail for the second of two identical requests.
/// </summary>
public static class StudioClaimState
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
}

/// <summary>One Mindbody client per eShop identity (keyed by the identity's user name).</summary>
public class StudioClient
{
    [Key]
    [MaxLength(256)]
    public string UserName { get; set; } = string.Empty;
    [MaxLength(16)]
    public string State { get; set; } = StudioClaimState.Pending;
    [MaxLength(64)]
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int? HomeLocationId { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();
}

/// <summary>A booking this application placed (or cancelled) for a shopper; key = the person and the thing asked for.</summary>
public class StudioBooking
{
    [MaxLength(256)]
    public string UserName { get; set; } = string.Empty;
    [MaxLength(16)]
    public string Kind { get; set; } = string.Empty;
    [MaxLength(128)]
    public string TargetKey { get; set; } = string.Empty;
    [MaxLength(16)]
    public string State { get; set; } = StudioClaimState.Pending;
    public long? MindbodyBookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();
}
