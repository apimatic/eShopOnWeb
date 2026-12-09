using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A shopper's one-to-one session. Key (IdentityKey, SessionTypeId, StartUtc) is the booking claim.
/// </summary>
public class StudioAppointmentBooking : IAggregateRoot
{
    public const int Claiming = 0;
    public const int Booked = 1;
    public const int Cancelling = 2;
    public const int Cancelled = 3;

    public string IdentityKey { get; set; } = string.Empty;
    public int SessionTypeId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public string BookingId { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public long? MindbodyAppointmentId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    public int State { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
    public int Version { get; set; }
}
