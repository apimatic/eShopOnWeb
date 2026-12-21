using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// The caller's identity, taken only from the validated JWT. The reference is a stable
/// hash of the account identifier, which is used as the Maxio customer reference; this
/// keeps the userId-to-customer mapping in Maxio itself (the system of record) rather
/// than in a local database.
/// </summary>
public sealed record ShopperIdentity(string CustomerReference, string Email, string FirstName, string LastName)
{
    public static ShopperIdentity FromPrincipal(ClaimsPrincipal principal)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? principal.FindFirstValue("sub")
                    ?? principal.FindFirstValue(ClaimTypes.Name)
                    ?? principal.Identity?.Name;

        if (string.IsNullOrWhiteSpace(rawId))
        {
            throw new InvalidOperationException("The bearer token does not contain a user identity.");
        }

        var id = rawId.Trim();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop-customer:" + id.ToLowerInvariant()));
        var reference = "eshop-user-" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();

        var email = principal.FindFirstValue(ClaimTypes.Email)
                    ?? principal.FindFirstValue("email")
                    ?? (id.Contains('@') ? id : $"{Sanitize(id)}@eshop.local");

        var firstName = Sanitize(email.Split('@')[0]);
        return new ShopperIdentity(reference, email, firstName.Length == 0 ? "eShop" : firstName, "Customer");
    }

    /// <summary>One subscription per shopper and plan; used as the Maxio subscription reference.</summary>
    public string SubscriptionReference(string planHandle) => $"eshop-subscription:{CustomerReference}:{planHandle}";

    private static string Sanitize(string value) =>
        new string(value.Where(char.IsLetterOrDigit).Take(30).ToArray());
}
