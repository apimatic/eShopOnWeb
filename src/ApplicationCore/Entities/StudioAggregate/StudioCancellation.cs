using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>Claim for one cancellation write. Key = (kind, booking id).</summary>
public class StudioCancellation
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    public string Kind { get; set; } = string.Empty;
    public string BookingId { get; set; } = string.Empty;
    public string ClientKey { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
