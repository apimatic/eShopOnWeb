using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Claim + mapping: eShopOnWeb user -> Maxio customer. The primary key (UserId) is the duplicate guard:
/// the row is inserted BEFORE any Maxio call is made, so a second concurrent caller is refused by the store.
/// </summary>
public class MaxioCustomerLink
{
    public const string Claiming = "Claiming";
    public const string Linked = "Linked";
    public const string Unknown = "Unknown";

    public string UserId { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    /// <summary>Value sent as the Maxio customer reference (the eShop user id).</summary>
    public string Reference { get; set; } = string.Empty;
    public string Status { get; set; } = Claiming;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
