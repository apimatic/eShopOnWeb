namespace Microsoft.eShopWeb.ApplicationCore.Entities.MaxioBilling;

/// <summary>
/// Claim + link between an eShop user and their Maxio customer. The primary key (UserId) is the
/// claim: the store refuses a second row for the same user before any Maxio call is made.
/// </summary>
public class MaxioCustomerLink
{
    public const string PENDING = "Pending";
    public const string ACTIVE = "Active";

    public string UserId { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public string Status { get; set; } = PENDING;
}
