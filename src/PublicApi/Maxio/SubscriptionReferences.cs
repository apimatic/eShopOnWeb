using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Deterministic Maxio <c>reference</c> values for the customers and subscriptions this app
/// creates. A reference is the app-supplied unique identifier Maxio stores alongside its own
/// id — the reconciliation key used to settle ambiguous write outcomes and to re-link an
/// account after the (in-memory, per-run) claim store resets.
/// <para>
/// The JWT userName is an arbitrary identity string, and the Maxio map documents no charset
/// for <c>reference</c>, so references are built from an ASCII-safe slug of the value plus a
/// short content hash of the full value: deterministic, collision-resistant across distinct
/// user names, and wire-safe.
/// </para>
/// </summary>
public static class SubscriptionReferences
{
    private const int SlugMaxLength = 24;

    public static string CustomerReference(string userName)
        => $"eshop-cust-{Slug(userName)}-{Hash8(userName)}";

    public static string SubscriptionReference(string userName, string planHandle)
        => $"eshop-sub-{Slug(planHandle)}-{Slug(userName)}-{Hash8(userName)}";

    private static string Slug(string value)
    {
        var slug = Regex.Replace(value.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > SlugMaxLength)
        {
            slug = slug[..SlugMaxLength].Trim('-');
        }

        return slug.Length > 0 ? slug : "user";
    }

    private static string Hash8(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();
}