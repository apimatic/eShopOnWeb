using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The shop account that is buying a subscription. <see cref="Reference"/> is the stable key that
/// ties the account to its billing customer.
/// </summary>
public record Subscriber
{
    private Subscriber(string reference, string email, string firstName, string lastName)
    {
        Reference = reference;
        Email = email;
        FirstName = firstName;
        LastName = lastName;
    }

    public string Reference { get; }
    public string Email { get; }
    public string FirstName { get; }
    public string LastName { get; }

    /// <summary>
    /// The user name is the reference, matching how orders and baskets identify their buyer. Accounts
    /// carry no real name, while the billing system requires one, so it is derived from the email.
    /// </summary>
    public static Subscriber FromAccount(string userName, string? email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var address = string.IsNullOrWhiteSpace(email) ? userName : email;
        var at = address.IndexOf('@');
        var firstName = at > 0 ? address[..at] : address;

        return new Subscriber(userName, address, firstName, "(eShopOnWeb)");
    }
}
