using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one billing operation. The primary key (<see cref="Key"/>) is what refuses a second
/// concurrent request for the same operation before it reaches Maxio.
/// </summary>
public class MaxioOperationClaim
{
    public const string InFlight = "InFlight";
    public const string Succeeded = "Succeeded";

    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = InFlight;
    public string? ResultJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
