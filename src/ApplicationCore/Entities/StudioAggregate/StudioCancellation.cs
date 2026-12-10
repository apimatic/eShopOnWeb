using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>Claim for a cancellation ("class:id" / "appt:id"); the primary key refuses a second one.</summary>
public class StudioCancellation
{
    public string CancelKey { get; set; } = string.Empty;
    public string ShopperKey { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
