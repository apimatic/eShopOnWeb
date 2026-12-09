using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one billing write (insert-or-fail on the primary key) so identical requests
/// result in a single Maxio write. Status: InProgress, Done.
/// </summary>
public class MaxioWriteClaim
{
    public const string InProgress = "InProgress";
    public const string Done = "Done";

    public string ClaimKey { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string Status { get; set; } = InProgress;
    public DateTime TakenAtUtc { get; set; }
    public string? ResultRef { get; set; }
}
