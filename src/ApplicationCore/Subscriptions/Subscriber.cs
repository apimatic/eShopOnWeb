using System;
using System.Globalization;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb shopper on whose behalf a billing operation runs.
/// </summary>
public sealed record Subscriber
{
    private const string FallbackLastName = "Shopper";

    private Subscriber(string buyerId, string email, string firstName, string lastName)
    {
        BuyerId = buyerId;
        Email = email;
        FirstName = firstName;
        LastName = lastName;
    }

    /// <summary>
    /// Stable identity of the shopper inside eShopOnWeb. This is the same buyer id the basket and order flows
    /// use (the user name), normalised so that differently-cased sign-ins map to one billing customer.
    /// </summary>
    public string BuyerId { get; }

    public string Email { get; }

    public string FirstName { get; }

    public string LastName { get; }

    /// <summary>
    /// Builds the subscriber for an eShopOnWeb user. The identity store keeps no personal name, so the name the
    /// billing system requires is derived from the mailbox name.
    /// </summary>
    public static Subscriber ForUser(string userName, string? email)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required to identify the subscriber.", nameof(userName));
        }

        var buyerId = userName.Trim().ToLowerInvariant();
        var contactEmail = string.IsNullOrWhiteSpace(email) ? userName.Trim() : email.Trim();

        var separator = contactEmail.IndexOf('@');
        var mailbox = separator > 0 ? contactEmail[..separator] : contactEmail;
        var nameParts = mailbox.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var firstName = nameParts.Length > 0 ? Capitalize(nameParts[0]) : mailbox;
        var lastName = nameParts.Length > 1 ? Capitalize(string.Join(' ', nameParts[1..])) : FallbackLastName;

        return new Subscriber(buyerId, contactEmail, firstName, lastName);
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : string.Concat(value[..1].ToUpper(CultureInfo.InvariantCulture), value[1..]);
}
