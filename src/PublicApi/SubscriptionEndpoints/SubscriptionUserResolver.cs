using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated caller (from the JWT) into the profile used to create/locate
/// their Maxio customer record.
/// </summary>
internal static class SubscriptionUserResolver
{
    public sealed record CallerProfile(string UserName, string FirstName, string LastName, string Email);

    public static async Task<CallerProfile> ResolveAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager,
        CancellationToken cancellationToken = default)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new InvalidOperationException("The authenticated principal does not carry a user name claim.");
        }

        var user = await userManager.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user.Email! : userName;

        var localPart = email.Contains('@') ? email.Split('@')[0] : email;
        var firstName = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(localPart);

        return new CallerProfile(userName, firstName, "Subscriber", email);
    }
}