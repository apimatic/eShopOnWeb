using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// A claim on one intent (primary key = the intent's key). Inserted before the Mindbody call, so two identical
/// requests produce one Mindbody write. The recorded result lives on the claim.
/// </summary>
public class StudioClaim
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public DateTimeOffset ClaimedAt { get; set; }
    /// <summary>Serialized result for the waiting duplicates.</summary>
    public string? Result { get; set; }
}

public static class StudioClaimStatus
{
    public const string Pending = "Pending";
    public const string Done = "Done";
}
