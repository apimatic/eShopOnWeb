namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionCustomerDto
{
    public long Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string? Email { get; set; }
}