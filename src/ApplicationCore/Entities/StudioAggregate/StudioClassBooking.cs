using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A shopper's place in a studio class. Key (IdentityKey, MindbodyClassId) is the booking claim.
/// </summary>
public class StudioClassBooking : IAggregateRoot
{
    public const int Claiming = 0;
    public const int Booked = 1;
    public const int Cancelling = 2;
    public const int Cancelled = 3;

    public string IdentityKey { get; set; } = string.Empty;
    public int MindbodyClassId { get; set; }
    /// <summary>The id the mobile app uses to cancel.</summary>
    public string BookingId { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int State { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
    public int Version { get; set; }
}
