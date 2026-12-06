using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write. The string primary key is what refuses a second caller.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public Guid ClaimId { get; set; }
    public string Operation { get; set; } = string.Empty;
    public string State { get; set; } = InFlight;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime LeaseExpiresAtUtc { get; set; }

    public const string InFlight = "InFlight";
    public const string Unknown = "Unknown";
}
