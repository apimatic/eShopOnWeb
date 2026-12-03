namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>Links a signed-in user (JWT name claim) to the Maxio customer that holds their subscriptions.</summary>
public class MaxioCustomerLink
{
    public string UserName { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
}
