namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriberInfo(
    string UserName,
    string Email,
    string FirstName,
    string LastName)
{
    public string CustomerReference => $"eshop:{UserName}";
}
