using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Links an eShop identity (by user name) to its Mindbody client. The primary key is the claim:
/// the first writer owns client creation, a second concurrent writer is refused by the store.
/// </summary>
public class StudioClientLink
{
    public const string CREATING = "Creating";
    public const string LINKED = "Linked";

    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = CREATING;
    public string? MindbodyClientId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Claim for one booking (user + kind + reference) so a re-sent request never books twice.
/// </summary>
public class StudioBookingClaim
{
    public const string PENDING = "Pending";
    public const string COMPLETE = "Complete";
    public const string CANCELLED = "Cancelled";
    public const string UNKNOWN = "Unknown";

    public string UserName { get; set; } = string.Empty;
    /// <summary>"class" or "appointment"</summary>
    public string Kind { get; set; } = string.Empty;
    /// <summary>classId, or sessionTypeId:startUtc</summary>
    public string Reference { get; set; } = string.Empty;
    public string Status { get; set; } = PENDING;
    public long? BookingId { get; set; }
    public string? ResultJson { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
