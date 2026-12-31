using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user a subscription is billed to.
/// </summary>
public class Subscriber
{
    public Subscriber(string userName, string email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(email, nameof(email));

        UserName = userName.Trim();
        Email = email.Trim();
        // Identity treats user names case-insensitively and the token carries whatever casing the user signed in with,
        // so the casing must be normalised or one user could end up with several billing customers.
        Reference = $"eshoponweb:{UserName.ToLowerInvariant()}";
        FirstName = UserName.Split('@', 2)[0] is { Length: > 0 } localPart ? localPart : UserName;
    }

    public string UserName { get; }
    public string Email { get; }

    /// <summary>
    /// Stable key identifying this user in the billing system. It is the only user/customer mapping there is, so
    /// nothing has to be stored (or can drift) on the eShopOnWeb side.
    /// </summary>
    public string Reference { get; }

    // eShopOnWeb does not collect names, but the billing system requires them.
    public string FirstName { get; }
    public string LastName => "Shopper";
}
