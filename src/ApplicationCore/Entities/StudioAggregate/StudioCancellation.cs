using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>The claim on cancelling one booking: the primary key (kind, booking id) refuses a second cancel in flight.</summary>
public class StudioCancellation
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public string State { get; set; } = Pending;
    public DateTimeOffset ClaimedAt { get; set; }
}
