using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one studio write. The primary key is the refusal of a second caller:
/// the row is inserted before the Mindbody call is made.
/// Key examples: "client:{user}", "class:{clientId}:{classId}", "appt:{clientId}:{sessionTypeId}:{startUtc}".
/// </summary>
public class StudioClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    /// <summary>The Mindbody id the write produced (client id, visit id or appointment id).</summary>
    public string? Result { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>Optimistic concurrency token, used when a stale claim is taken over.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();
}
