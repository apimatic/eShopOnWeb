using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A durable claim on a billing-system write, so that two identical requests become one write.
/// </summary>
public class MaxioClaim
{
    public const string InFlight = "InFlight";
    public const string Done = "Done";

    public string Key { get; set; } = string.Empty;
    public Guid ClaimId { get; set; }
    public string State { get; set; } = InFlight;
    public DateTimeOffset TakenAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? ResultJson { get; set; }
}
