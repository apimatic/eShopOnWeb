using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity to the studio client created for it. The primary key (the identity key)
/// is what makes "create the client once" atomic: a second claim for the same shopper is refused by the store.
/// </summary>
public class StudioClientLink
{
    public const string CreatingStatus = "Creating";
    public const string ActiveStatus = "Active";

    public string IdentityKey { get; set; } = string.Empty;
    public string Status { get; set; } = CreatingStatus;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; }
}
