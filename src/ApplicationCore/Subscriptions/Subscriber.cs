using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user as known to the billing system.
/// </summary>
/// <param name="Reference">
/// Stable identifier stored on the billing customer. It is derived from the user name rather than the
/// identity row id, so it survives a re-seeded database and is the same across hosts.
/// </param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName)
{
    private const string FallbackLastName = "Shopper";

    public static Subscriber ForUser(string userName, string? email)
    {
        Guard.Against.NullOrWhiteSpace(userName);

        var address = string.IsNullOrWhiteSpace(email) ? userName : email;

        // eShopOnWeb does not capture a person's name, but the billing system requires one.
        var localPart = address.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_' }, 2, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? parts[0] : address;
        var lastName = parts.Length > 1 ? parts[1] : FallbackLastName;

        return new Subscriber(userName.Trim().ToLowerInvariant(), address, firstName, lastName);
    }
}
