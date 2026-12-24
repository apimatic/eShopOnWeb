using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Models.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the caller's eShopOnWeb identity from the JWT (the "name" claim)
/// and builds the stable billing identity used as the Maxio customer reference.
/// The caller's identity is never taken from the request body.
/// </summary>
internal static class SubscriptionEndpointIdentity
{
    public static async Task<BillingCustomer?> ResolveAsync(HttpContext httpContext)
    {
        var userName = httpContext.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var userManager = httpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var displayName = string.IsNullOrWhiteSpace(user.UserName) ? email : user.UserName;

        // Use the login name as the stable Maxio reference. eShopOnWeb user names
        // are unique, and unlike the Identity row id this value survives the
        // in-memory database being reseeded on restart.
        return new BillingCustomer(
            Reference: $"eshop-user-{user.UserName}",
            Email: email,
            FirstName: displayName,
            LastName: "Subscriber");
    }
}