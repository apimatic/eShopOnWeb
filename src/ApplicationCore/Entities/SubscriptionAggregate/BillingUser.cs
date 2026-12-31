using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// The shopper as the billing system needs to know them.
/// </summary>
public record BillingUser(string UserName, string Email)
{
    /// <summary>
    /// Stable key of this shopper at the billing provider. It is derived from the user name, not the
    /// Identity user id, because ids are regenerated whenever the in-memory database is reseeded.
    /// </summary>
    public string CustomerReference => UserName.Trim().ToLowerInvariant();

    /// <summary>
    /// The billing provider requires a first and last name; Identity stores neither, so both are
    /// derived from the email address.
    /// </summary>
    public NewBillingCustomer ToNewCustomer()
    {
        var localPart = Email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : CustomerReference;
        var lastName = parts.Length > 1 ? string.Join(' ', parts[1..]) : "Shopper";

        return new NewBillingCustomer(CustomerReference, firstName, lastName, Email);
    }
}

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);
