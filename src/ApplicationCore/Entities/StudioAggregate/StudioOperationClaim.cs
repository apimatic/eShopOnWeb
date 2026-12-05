using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one studio write (a booking or a cancellation), taken before the call to the studio
/// system so that a repeated request is stopped before it reaches it.
/// </summary>
public class StudioOperationClaim
{
    public const string Pending = "Pending";
    public const string Unknown = "Unknown";
    public const string Done = "Done";

    public string Key { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? Result { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
}
