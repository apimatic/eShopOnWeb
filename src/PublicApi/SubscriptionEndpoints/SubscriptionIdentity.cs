using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Derives everything needed to talk to Maxio from the authenticated JWT identity.
/// The stable, opaque references are what make customer and subscription creation idempotent:
/// a repeated request always resolves to the same Maxio records.
/// </summary>
public sealed record SubscriptionIdentity(
    string UserName,
    string CustomerReference,
    string Email,
    string FirstName,
    string LastName)
{
    public static SubscriptionIdentity FromClaimsPrincipal(ClaimsPrincipal principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            throw new InvalidOperationException("The subscription endpoints require an authenticated user.");
        }

        var userName = principal.Identity.Name
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst("sub")?.Value
            ?? throw new InvalidOperationException("The authenticated token has no usable identity claim.");

        userName = userName.Trim();
        if (userName.Length == 0)
        {
            throw new InvalidOperationException("The authenticated token has an empty identity claim.");
        }

        var normalized = userName.ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("eshop-subscriber:" + normalized)))
            .ToLowerInvariant();

        var email = principal.FindFirst(ClaimTypes.Email)?.Value;
        if (string.IsNullOrWhiteSpace(email))
        {
            email = normalized.Contains('@') ? normalized : $"{normalized}@users.eshop.invalid";
        }

        var (firstName, lastName) = SplitName(email);
        return new SubscriptionIdentity(
            userName,
            $"eshop-customer:{hash[..32]}",
            email.Trim(),
            firstName,
            lastName);
    }

    /// <summary>A deterministic Maxio subscription reference for this shopper and plan.</summary>
    public string SubscriptionReferenceFor(string planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var safeHandle = Regex.Replace(planHandle.Trim().ToLowerInvariant(), "[^a-z0-9_-]", "-");
        if (safeHandle.Length > 60)
        {
            safeHandle = safeHandle[..60];
        }

        return $"eshop-subscription:{CustomerReference.Split(':').Last()}:{safeHandle}";
    }

    private static (string First, string Last) SplitName(string email)
    {
        var localPart = email.Split('@')[0];
        var parts = Regex.Split(localPart, @"[._+\-]+").Where(p => p.Length > 0).ToArray();
        var first = parts.Length > 0 ? parts[0] : "eShop";
        var last = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "Customer";

        return (Capitalize(first), Capitalize(last));
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];
}
