using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>A shopper's studio (Mindbody) client. PK = the eShop user id, so a shopper becomes a client once.</summary>
public class StudioClient
{
    [Key, MaxLength(450)] public string UserId { get; set; } = "";
    [MaxLength(64)] public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    /// <summary>Creating | Created</summary>
    [MaxLength(16)] public string Status { get; set; } = "Creating";
    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// One studio booking, and at the same time the claim that stops it being made twice. The primary key is derived from what
/// the booking is for, so the second request for the same booking is refused by the store before Mindbody is called.
/// </summary>
public class StudioBooking
{
    [Key, MaxLength(300)] public string ClaimKey { get; set; } = "";
    [MaxLength(450)] public string UserId { get; set; } = "";
    /// <summary>class | appointment</summary>
    [MaxLength(16)] public string Kind { get; set; } = "";
    /// <summary>Pending | Booked | Unknown | Cancelled</summary>
    [MaxLength(16)] public string Status { get; set; } = "Pending";
    public long? MindbodyBookingId { get; set; }
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>Claim for a cancellation; PK = booking id (+kind) so a repeated DELETE is refused by the store.</summary>
public class StudioCancellation
{
    [Key, MaxLength(64)] public string ClaimKey { get; set; } = "";
    /// <summary>Pending | Done</summary>
    [MaxLength(16)] public string Status { get; set; } = "Pending";
    public DateTime CreatedUtc { get; set; }
}
