using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A claim on one studio write (client create, booking, cancellation), taken before the Mindbody call so that a
/// repeated or concurrent identical request never reaches the provider twice. The primary key is the refusal.
/// </summary>
public class StudioClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Released = "Released";
    public const string Unknown = "Unknown";

    public string Key { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Owner { get; set; } = "";
    public string State { get; set; } = Pending;
    public string? ProviderId { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    /// <summary>Concurrency token: exactly one caller wins a takeover.</summary>
    public int Version { get; set; }
}
