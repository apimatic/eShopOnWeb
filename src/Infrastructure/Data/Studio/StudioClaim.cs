using System;

namespace Microsoft.eShopWeb.Infrastructure.Data.Studio;

/// <summary>
/// A claim on one studio write (client creation, a booking or a cancellation). The primary key is the
/// claim key, so a second claim for the same thing is refused by the store itself.
/// </summary>
public class StudioClaim
{
    public const string Claiming = "Claiming";
    public const string Done = "Done";

    public string Key { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string State { get; set; } = Claiming;
    /// <summary>Serialized result recorded by the first caller (what a repeat request answers with).</summary>
    public string? ResultJson { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
