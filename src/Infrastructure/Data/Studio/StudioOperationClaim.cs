using System;

namespace Microsoft.eShopWeb.Infrastructure.Data.Studio;

/// <summary>
/// One row per studio write intent. The primary key makes the claim insert-or-fail, so the same
/// request arriving twice (an app retry, two instances) acts on Mindbody once.
/// </summary>
public class StudioOperationClaim
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";

    public string ClaimKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public long? BookingId { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
