using System;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionUserExtensions
{
    public static async Task<SubscriptionUser> ToSubscriptionUserAsync(this ClaimsPrincipal principal, UserManager<ApplicationUser>? userManager)
    {
        var username = principal.Identity?.Name
            ?? principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue(JwtRegisteredClaimNames.Sub);

        if (string.IsNullOrWhiteSpace(username))
        {
            throw new UnauthorizedAccessException("The authenticated principal does not contain a usable identity claim.");
        }

        var claimEmail = principal.FindFirstValue(ClaimTypes.Email)
            ?? principal.FindFirstValue(JwtRegisteredClaimNames.Email);

        ApplicationUser? applicationUser = null;
        if (userManager is not null)
        {
            applicationUser = await userManager.FindByNameAsync(username);
            if (applicationUser is null && !string.IsNullOrWhiteSpace(claimEmail))
            {
                applicationUser = await userManager.FindByEmailAsync(claimEmail);
            }

            if (applicationUser is null && username.Contains('@'))
            {
                applicationUser = await userManager.FindByEmailAsync(username);
            }
        }

        var userKey = applicationUser?.Id ?? username.Trim().ToLowerInvariant();
        var email = applicationUser?.Email ?? claimEmail ?? username;
        var localPart = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var (firstName, lastName) = SplitName(localPart);

        return new SubscriptionUser
        {
            Key = userKey,
            Email = email,
            FirstName = firstName,
            LastName = lastName
        };
    }

    private static (string FirstName, string LastName) SplitName(string localPart)
    {
        var trimmed = localPart.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return ("eShop", "Customer");
        }

        var parts = trimmed.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return (parts[0], string.Join(" ", parts.Skip(1)));
        }

        return (trimmed, "Customer");
    }
}
