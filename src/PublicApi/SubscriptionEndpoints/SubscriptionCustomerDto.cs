namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionCustomerDto
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}
