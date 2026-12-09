using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken (as a primary-key insert) before a billing write is sent to Maxio, so that a second
/// concurrent request for the same operation is refused by the store before it reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public const string InFlight = "InFlight";
    public const string Unknown = "Unknown";

    public string Key { get; set; } = string.Empty;
    public Guid Reference { get; set; }
    public string Status { get; set; } = InFlight;
    public DateTimeOffset CreatedAt { get; set; }
}
