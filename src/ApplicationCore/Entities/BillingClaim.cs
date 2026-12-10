using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The composite primary key
/// (Operation, Key) makes the store refuse a second concurrent claim for the same write.
/// </summary>
public class BillingClaim
{
    public const string InFlight = "InFlight";
    public const string Unknown = "Unknown";

    public string Operation { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = InFlight;
    public DateTime ClaimedAt { get; set; } = DateTime.UtcNow;
}
