using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>Claim (and tombstone) for cancelling a booking; key (kind, studio booking id).</summary>
public class StudioCancellation
{
    public string Kind { get; set; } = string.Empty;
    public long MindbodyBookingId { get; set; }
    public string OwnerUserName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
