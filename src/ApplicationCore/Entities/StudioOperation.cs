using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Claim for one studio write (a booking or a cancellation). The primary key is the claim;
/// a second request for the same key is refused by the store and waits for the first result.
/// </summary>
public class StudioOperation
{
    public const string PENDING = "Pending";
    public const string DONE = "Done";

    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    /// <summary>Booking id (visit id / appointment id) recorded on success.</summary>
    public string? ResultId { get; set; }
    /// <summary>Owning client key, used to check cancel ownership of bookings made here.</summary>
    public string? ClientKey { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
