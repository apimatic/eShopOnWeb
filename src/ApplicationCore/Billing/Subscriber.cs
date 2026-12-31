using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user on whose behalf billing operations are performed.
/// </summary>
public class Subscriber
{
    private const string REFERENCE_PREFIX = "eshopweb:";

    public Subscriber(string userName, string? email = null)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        // User names are case-insensitive in Identity, but the token carries whatever casing was typed at login.
        // Without normalization "Demo@x" and "demo@x" would become two billing customers.
        Reference = REFERENCE_PREFIX + userName.Trim().ToLowerInvariant();
        Email = string.IsNullOrWhiteSpace(email) ? userName.Trim() : email.Trim();
    }

    /// <summary>
    /// Key that ties the user to their customer record in the billing system. It is derived from the user name - the same
    /// identity baskets and orders use - so the link needs no local storage and survives a rebuilt identity database.
    /// </summary>
    public string Reference { get; }

    public string Email { get; }

    /// <summary>eShopOnWeb does not collect names, but the billing system requires them.</summary>
    public string FirstName => Email.Split('@', 2)[0] is { Length: > 0 } localPart ? localPart : Email;

    public string LastName => "(eShopOnWeb)";
}
