using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public static SubscriptionCustomer? GetCustomer(HttpContext context)
    {
        var reference = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var email = context.User.FindFirstValue(ClaimTypes.Email);
        if (string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? email : localPart;

        return new SubscriptionCustomer
        {
            Reference = reference,
            FirstName = firstName,
            LastName = "eShopOnWeb",
            Email = email
        };
    }
}
