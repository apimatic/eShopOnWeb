using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a billing write. The primary key (<see cref="Key"/>) is what refuses a second
/// concurrent claim for the same write.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}
