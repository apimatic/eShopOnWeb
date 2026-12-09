using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A booking made through this app. The primary key (shopper + thing booked) is the claim that makes
/// a repeated request one booking; it also records who owns the booking, for cancellation.
/// </summary>
public class StudioBooking
{
    public const string Class = "class";
    public const string Appointment = "appointment";
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";

    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string IdentityKey { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public long? BookingId { get; set; }
    public int ClassOrSessionId { get; set; }
    public DateTime? StartUtc { get; set; }
    public string? ResultJson { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public DateTime LeaseUntilUtc { get; set; }
}
