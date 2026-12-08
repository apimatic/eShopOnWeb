using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one billing write, taken before the Maxio call is made. The primary key refuses a second claim
/// for the same key, so two concurrent callers cannot both reach Maxio.
/// </summary>
public class MaxioWriteClaim
{
    public const string STATE_IN_PROGRESS = "InProgress";
    public const string STATE_UNKNOWN = "Unknown";

    public string ClaimKey { get; set; } = string.Empty;
    public string State { get; set; } = STATE_IN_PROGRESS;
    public DateTimeOffset CreatedAt { get; set; }
}
