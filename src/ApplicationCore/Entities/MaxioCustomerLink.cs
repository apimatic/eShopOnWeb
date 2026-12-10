namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links a shop user (JWT name) to the Maxio customer that represents them.
/// The primary key doubles as the claim that stops two requests creating the customer twice.
/// </summary>
public class MaxioCustomerLink
{
    public string ShopperName { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
}
