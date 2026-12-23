namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>The billing system's record of an eShopOnWeb shopper.</summary>
public sealed record BillingCustomer
{
    public required long Id { get; init; }

    /// <summary>The eShopOnWeb-owned key that links this customer back to a shopper. See <see cref="BillingCustomerReference"/>.</summary>
    public string? Reference { get; init; }

    public string? Email { get; init; }
}

/// <summary>Details used to create a customer in the billing system.</summary>
public sealed record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);
