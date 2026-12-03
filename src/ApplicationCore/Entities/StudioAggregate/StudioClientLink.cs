using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (JWT name) to the studio client created for it. The primary key is
/// the claim that stops a second concurrent "create the client" from reaching the studio.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    public string IdentityName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public string State { get; set; } = Pending;
    /// <summary>Concurrency token for taking over a stale claim.</summary>
    public int Attempt { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}
