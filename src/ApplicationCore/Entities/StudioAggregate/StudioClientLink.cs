using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity to its single studio client. The primary key (the eShop user id) is the
/// claim that makes "create the studio client once" safe under concurrency and client retries.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Linked = "Linked";

    public string UserId { get; set; } = string.Empty;
    public string NewId { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? ClientId { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
}
