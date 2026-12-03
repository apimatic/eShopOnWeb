using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>Claim for cancelling one booking; the primary key is the booking id.</summary>
public class StudioCancellation
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    public Guid BookingId { get; set; }
    public string State { get; set; } = Pending;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
