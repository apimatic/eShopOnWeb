using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a studio write (client creation, class booking, appointment booking, cancellation).
/// The primary key is derived from what the write is for, so a second identical request cannot insert a
/// second claim and never reaches Mindbody a second time.
/// </summary>
public class StudioClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    /// <summary>Deterministic key, e.g. "class|USER|123".</summary>
    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    /// <summary>The Mindbody id the write produced (client id, visit id, appointment id).</summary>
    public string? ExternalId { get; set; }
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    /// <summary>True when the SDK call failed after Mindbody may have acted and the outcome is not settled yet.</summary>
    public bool OutcomeUnknown { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
