using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionCustomerProfile
{
    public SubscriptionCustomerProfile(string reference, string email, string firstName, string lastName)
    {
        Reference = reference;
        Email = email;
        FirstName = firstName;
        LastName = lastName;
    }

    public string Reference { get; }
    public string Email { get; }
    public string FirstName { get; }
    public string LastName { get; }
}

internal static class SubscriptionIdentity
{
    private const string CustomerReferencePrefix = "eshopweb:";

    public static string? GetUserName(ClaimsPrincipal? user)
    {
        return user?.FindFirst(ClaimTypes.Name)?.Value
            ?? user?.FindFirst("unique_name")?.Value
            ?? user?.Identity?.Name;
    }

    public static string BuildCustomerReference(string username)
    {
        return CustomerReferencePrefix + username.Trim().ToLowerInvariant();
    }

    public static async Task<SubscriptionCustomerProfile> BuildProfileAsync(
        string username,
        UserManager<ApplicationUser> userManager)
    {
        var appUser = await userManager.FindByNameAsync(username)
            ?? await userManager.FindByEmailAsync(username);

        var email = !string.IsNullOrWhiteSpace(appUser?.Email) ? appUser.Email! : username;
        if (!email.Contains('@'))
        {
            email = $"{email}@eshoponweb.local";
        }

        var localPart = email.Split('@')[0];
        var segments = localPart
            .Split(new[] { '.', '_', '-' }, System.StringSplitOptions.RemoveEmptyEntries);

        var firstName = segments.Length > 0 ? segments[0] : "eShop";
        var lastName = segments.Length > 1 ? string.Join(" ", segments.Skip(1)) : "Customer";

        return new SubscriptionCustomerProfile(
            BuildCustomerReference(username),
            email,
            firstName,
            lastName);
    }
}
