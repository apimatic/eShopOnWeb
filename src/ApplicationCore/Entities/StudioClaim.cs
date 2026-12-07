using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a studio (Mindbody) write. The primary key is the claim key, so the store refuses a second
/// claim for the same operation; the row then records how the operation ended (and the Mindbody ids).
/// </summary>
public class StudioClaim
{
    public const string PENDING = "Pending";
    public const string DONE = "Done";

    public string Key { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string Status { get; set; } = PENDING;
    public string? Ref1 { get; set; }
    public string? Ref2 { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
