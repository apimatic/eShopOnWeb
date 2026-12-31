using System;
using System.Linq;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user as the billing system needs to see them.
/// </summary>
public record Subscriber
{
    private const string REFERENCE_PREFIX = "eshop:";

    private Subscriber(string reference, string email, string firstName, string lastName)
    {
        Reference = reference;
        Email = email;
        FirstName = firstName;
        LastName = lastName;
    }

    /// <summary>
    /// Unique key of the billing customer. It is derived from the user name rather than the Identity
    /// user ID because user IDs are regenerated whenever the database is re-seeded, which would
    /// create a second billing customer for the same shopper.
    /// </summary>
    public string Reference { get; }

    public string Email { get; }
    public string FirstName { get; }
    public string LastName { get; }

    public static Subscriber Create(string userName, string? email = null)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var contactEmail = string.IsNullOrWhiteSpace(email) ? userName : email;

        // The billing system requires a first and last name, which eShopOnWeb does not collect.
        var nameParts = contactEmail.Split('@')[0]
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => char.ToUpperInvariant(part[0]) + part.Substring(1))
            .ToArray();

        var firstName = nameParts.Length > 0 ? nameParts[0] : "eShop";
        var lastName = nameParts.Length > 1 ? string.Join(' ', nameParts.Skip(1)) : "Shopper";

        return new Subscriber(REFERENCE_PREFIX + userName.ToLowerInvariant(), contactEmail, firstName, lastName);
    }
}
