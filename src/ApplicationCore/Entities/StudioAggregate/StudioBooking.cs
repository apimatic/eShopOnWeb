using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A shopper's booking in Mindbody. The composite primary key (user, kind, target) is the claim that stops
/// a second request for the same place from reaching Mindbody.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public const string Claimed = "Claimed";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string UserId { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    public string TargetKey { get; set; } = string.Empty;
    public string State { get; set; } = Claimed;
    public long? BookingId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public DateTime? StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
    public Guid Version { get; set; } = Guid.NewGuid();
}
