using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one studio write (client creation, booking, cancellation). The primary key is the
/// claim key, so the store itself refuses a second claim for the same write.
/// </summary>
public class StudioClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Identity { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    /// <summary>The Mindbody id the write produced (client id, visit id, appointment id).</summary>
    public string? ResultId { get; set; }
    /// <summary>The JSON answer given to the caller, replayed when the write is repeated.</summary>
    public string? Detail { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
