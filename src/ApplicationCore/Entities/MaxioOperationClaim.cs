using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A durable claim taken before a Maxio write, so a second caller attempting the same operation is refused
/// by the store (primary key) before it reaches Maxio.
/// </summary>
public class MaxioOperationClaim
{
    public const string InFlight = "InFlight";
    public const string Done = "Done";
    public const string Unknown = "Unknown";

    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = InFlight;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
