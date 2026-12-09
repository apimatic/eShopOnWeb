using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>Claim + tombstone for a cancellation, so a repeated DELETE succeeds.</summary>
public class StudioCancellation
{
    public const string InProgress = "InProgress";
    public const string Completed = "Completed";

    public Guid BookingId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = InProgress;
    public DateTime CreatedUtc { get; set; }
}
