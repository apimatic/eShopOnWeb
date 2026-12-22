using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Derives the cosmetic first/last name Maxio requires on customer records from an
/// eShopOnWeb account identifier. eShopOnWeb profiles carry no separate name fields —
/// the account identifier (typically an email address) is the only source — so the
/// derivation is deterministic:
/// <list type="bullet">
/// <item>if the identifier contains '@', the email local part is used;</item>
/// <item>the remainder is split on spaces, dots, underscores and dashes;</item>
/// <item>multiple tokens become (first token, last token); a single token is used for both.</item>
/// </list>
/// The values are cosmetic; the authoritative link between the eShopOnWeb user and the
/// Maxio customer is the customer <c>reference</c>, which is the account identifier itself.
/// </summary>
public static class SubscriberNameParser
{
    private static readonly char[] Separators = { ' ', '.', '_', '-' };

    public static (string FirstName, string LastName) Parse(string userReference)
    {
        var source = userReference ?? string.Empty;

        var at = source.IndexOf('@', StringComparison.Ordinal);
        if (at > 0)
        {
            source = source.Substring(0, at);
        }

        var parts = source.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            parts = new[] { source.Trim() };
        }

        if (parts.Length == 1)
        {
            return (parts[0], parts[0]);
        }

        return (parts[0], parts[parts.Length - 1]);
    }
}

/// <summary>
/// Resolves subscribers from the eShopOnWeb identity store. The Maxio customer reference
/// is always the authenticated account identifier (the JWT name claim); the email address
/// is taken from the identity store when available and falls back to the identifier
/// itself when it is an email address.
/// </summary>
public class IdentitySubscriberResolver : ISubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentitySubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber> ResolveAsync(string userReference, CancellationToken cancellationToken = default)
    {
        var applicationUser = await _userManager.FindByNameAsync(userReference);

        var email = applicationUser?.Email;
        if (string.IsNullOrWhiteSpace(email) && userReference.Contains('@'))
        {
            email = userReference;
        }

        var (firstName, lastName) = SubscriberNameParser.Parse(userReference);

        return new Subscriber
        {
            Reference = userReference,
            Email = email,
            FirstName = firstName,
            LastName = lastName
        };
    }
}