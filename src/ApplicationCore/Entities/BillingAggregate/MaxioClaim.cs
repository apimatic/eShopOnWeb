using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// A claim on one billing write. The primary key is the claim key, so the store refuses a second claim for the same write.
/// </summary>
public class MaxioClaim
{
    public const string Pending = "Pending";
    public const string Settled = "Settled";
    public const string Unknown = "Unknown";

    public string ClaimKey { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? ResultRef { get; set; }
    public DateTime Created { get; set; } = DateTime.UtcNow;
}
