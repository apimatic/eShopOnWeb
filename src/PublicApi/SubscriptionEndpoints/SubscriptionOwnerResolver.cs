using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Derives the stable billing identity from the JWT-authenticated caller.
/// The token's name claim is the eShopOnWeb username, which is unique and stable;
/// Maxio never sees a mutable database id.
/// </summary>
public sealed class SubscriptionOwnerResolver
{
    private const string ReferencePrefix = "eshop-web:";

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionOwnerResolver(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public async Task<SubscriptionOwner> ResolveAsync(CancellationToken cancellationToken = default)
    {
        var principal = _httpContextAccessor.HttpContext?.User
            ?? throw new UnauthorizedAccessException("No authenticated caller is available.");

        var userName = FirstClaimValue(principal, ClaimTypes.Name, "name", "unique_name")
            ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("The token does not contain a user name.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var applicationUser = await _userManager.FindByNameAsync(userName).ConfigureAwait(false);

        var email = FirstClaimValue(principal, ClaimTypes.Email, "email", "preferred_username")
            ?? applicationUser?.Email
            ?? userName;

        var firstName = FirstClaimValue(principal, ClaimTypes.GivenName, "given_name");
        var lastName = FirstClaimValue(principal, ClaimTypes.Surname, "family_name");
        if (string.IsNullOrWhiteSpace(firstName) || string.IsNullOrWhiteSpace(lastName))
        {
            var parts = email.Split('@')[0]
                .Replace('.', ' ')
                .Replace('_', ' ')
                .Replace('-', ' ')
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            firstName ??= parts.FirstOrDefault();
            lastName ??= parts.Skip(1).FirstOrDefault();
        }

        return new SubscriptionOwner(
            Reference: ReferencePrefix + userName.Trim().ToLowerInvariant(),
            Email: email,
            FirstName: string.IsNullOrWhiteSpace(firstName) ? "eShop" : firstName!,
            LastName: string.IsNullOrWhiteSpace(lastName) ? "Subscriber" : lastName!);
    }

    private static string? FirstClaimValue(ClaimsPrincipal principal, params string[] types)
    {
        foreach (var type in types)
        {
            var value = principal.FindFirst(type)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}
