using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one billing write, so two identical requests result in one Maxio write.
/// </summary>
public class MaxioClaim
{
    public const string Open = "Open";
    public const string Done = "Done";

    public string ClaimKey { get; set; } = string.Empty;
    public string State { get; set; } = Open;
    public DateTime TakenAtUtc { get; set; }
    public string? ResultJson { get; set; }
}
