using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionCustomerDto
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;

    public static SubscriptionCustomerDto FromModel(BillingCustomer customer)
    {
        return new SubscriptionCustomerDto
        {
            Id = customer.Id,
            Reference = customer.Reference,
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Email = customer.Email
        };
    }
}
