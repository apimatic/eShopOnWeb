using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one studio write (a booking or a cancellation). The primary key is derived from what the
/// request is for, so a second identical request is refused by the store before it reaches Mindbody.
/// </summary>
public class StudioClaim
{
    public const string PENDING = "Pending";
    public const string DONE = "Done";

    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public string? Result { get; set; }
    public DateTime CreatedUtc { get; set; }
}
