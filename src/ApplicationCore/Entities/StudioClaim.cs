using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A durable claim on one studio (Mindbody) write. The primary key is a deterministic string built from what the
/// request is for, so the store itself refuses a second identical request before it can reach Mindbody.
/// The result of the first request is recorded on the claim so a repeated request can answer with it.
/// </summary>
public class StudioClaim
{
    public const string InProgress = "InProgress";
    public const string Succeeded = "Succeeded";
    public const string Unknown = "Unknown";

    public string ClaimKey { get; set; } = string.Empty;
    public string Status { get; set; } = InProgress;
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
