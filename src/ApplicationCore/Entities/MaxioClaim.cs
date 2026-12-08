using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a Maxio write, taken before the SDK call. The string primary key is what refuses a second
/// concurrent caller. A claim whose lease has expired (crashed holder) may be taken over.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = ClaimStates.InFlight;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? Result { get; set; }
}

public static class ClaimStates
{
    public const string InFlight = "InFlight";
    public const string Done = "Done";
    public const string Unknown = "Unknown";
}
