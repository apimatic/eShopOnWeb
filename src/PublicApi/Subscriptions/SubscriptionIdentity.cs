using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Models.Billing;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maps the JWT claims of the caller into the customer identity used with Maxio.
/// The stable key is the user id (nameid) when present; eShopOnWeb's older tokens carry
/// only the user name/email, so that is accepted as a fallback and remains stable too.
/// </summary>
public static class SubscriptionIdentity
{
    public static SubscriptionCustomer FromPrincipal(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                   ?? principal.FindFirstValue(JwtRegisteredClaimNamesSub)
                   ?? principal.FindFirstValue(ClaimTypes.Name)
                   ?? throw new InvalidOperationException("The bearer token does not contain a user identity.");

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("The bearer token does not contain a user identity.");
        }

        var email = principal.FindFirstValue(ClaimTypes.Email)
                    ?? principal.FindFirstValue(ClaimTypes.Name)
                    ?? name;

        // eShopOnWeb's ApplicationUser has no given/family name fields. Use optional token
        // claims when supplied, otherwise derive harmless values from the email address;
        // Maxio's Create-Customer schema requires both names to be non-empty.
        var localPart = email.Split('@')[0];
        var first = principal.FindFirstValue("given_name")
                    ?? SplitName(localPart).First;
        var last = principal.FindFirstValue("family_name")
                   ?? SplitName(localPart).Last;

        return new SubscriptionCustomer(
            Reference: name,
            Email: email,
            FirstName: first,
            LastName: last);
    }

    private const string JwtRegisteredClaimNamesSub = "sub";

    private static (string First, string Last) SplitName(string localPart)
    {
        var pieces = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var first = pieces.Length > 0 ? pieces[0] : localPart;
        var last = pieces.Length > 1 ? string.Join(" ", pieces.Skip(1)) : "Subscriber";
        return (EnsureName(first), EnsureName(last));
    }

    private static string EnsureName(string value) =>
        string.IsNullOrWhiteSpace(value) ? "Subscriber" : value;
}
