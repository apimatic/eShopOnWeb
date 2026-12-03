using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Claim and record of one studio booking. The key (shopper, kind, target) is the natural identity of the
/// request, so a repeated request cannot reach Mindbody a second time.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public const string Claimed = "Claimed";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";

    public string ShopperKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;

    public Guid BookingId { get; set; }
    public string Status { get; set; } = Claimed;
    /// <summary>Mindbody class id (class) or session type id (appointment).</summary>
    public long MindbodyTargetId { get; set; }
    /// <summary>Mindbody visit id (class) or appointment id (appointment).</summary>
    public long? MindbodyRefId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime ClaimedUtc { get; set; }
    public int Version { get; set; }
}
