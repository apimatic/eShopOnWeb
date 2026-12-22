using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps the authenticated eShopOnWeb identity (carried in the JWT) onto the Maxio customer
/// identity used by the subscription endpoints.
/// </summary>
internal static class MaxioCustomerInfoFactory
{
    /// <summary>
    /// Namespace prefix for Maxio customer references derived from eShopOnWeb users.
    /// </summary>
    public const string ReferencePrefix = "eshop-";

    /// <summary>
    /// Builds the Maxio customer reference for an eShopOnWeb user name.
    /// </summary>
    /// <remarks>
    /// The user name (rather than the database id) is used as the stable join key so the
    /// userId ↔ Maxio customer mapping also survives the in-memory database restarts used
    /// in local development, keeping subscriptions idempotent across runs.
    /// </remarks>
    public static string BuildReference(string userName) => $"{ReferencePrefix}{userName}";

    /// <summary>
    /// Reads the caller's user name from the JWT principal. The PublicApi access tokens carry
    /// the user name in the <see cref="ClaimTypes.Name"/> claim.
    /// </summary>
    public static string? GetUserName(ClaimsPrincipal principal)
    {
        var name = principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>
    /// Builds the Maxio customer identity for the given eShopOnWeb user.
    /// </summary>
    public static MaxioCustomerInfo Build(string userName, ApplicationUser? user)
    {
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email : userName;
        var (firstName, lastName) = DeriveNames(email);

        return new MaxioCustomerInfo
        {
            Reference = BuildReference(userName),
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Organization = "eShopOnWeb",
        };
    }

    /// <summary>
    /// Derives a display name from the e-mail/user-name local part, because eShopOnWeb
    /// identities do not carry separate first/last name fields. Deterministic: the same
    /// user always maps to the same Maxio customer name.
    /// </summary>
    private static (string FirstName, string LastName) DeriveNames(string emailOrUserName)
    {
        var localPart = emailOrUserName.Split('@')[0];
        var tokens = localPart
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length > 0)
            .ToList();

        if (tokens.Count == 0)
        {
            return ("Eshop", "Subscriber");
        }

        var firstName = Capitalize(tokens[0]);
        var lastName = tokens.Count > 1
            ? string.Join(" ", tokens.Skip(1).Select(Capitalize))
            : "eShop";

        return (firstName, lastName);
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value.Substring(1);
}