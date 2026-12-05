using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim taken (and saved) BEFORE a studio write is sent to Mindbody, and the ledger of what
/// each shopper booked. The primary key is the claim: a second request for the same booking
/// is refused by the store.
/// </summary>
public class StudioClaim
{
    /// <summary>e.g. class|user|classId, appointment|user|sessionType|startUtc|staff, cancel-class|user|bookingId</summary>
    [Key, MaxLength(450)]
    public string Key { get; set; } = string.Empty;

    /// <summary>class | appointment | cancel-class | cancel-appointment</summary>
    [MaxLength(32)]
    public string Kind { get; set; } = string.Empty;

    [MaxLength(256)]
    public string Owner { get; set; } = string.Empty;

    /// <summary>Pending | Booked | Cancelled</summary>
    [MaxLength(16)]
    public string Status { get; set; } = "Pending";

    public long? BookingId { get; set; }

    /// <summary>The answer already given for a booked claim (a resend gets exactly this).</summary>
    public string? ResultJson { get; set; }

    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    [ConcurrencyCheck]
    public int Version { get; set; }
}
