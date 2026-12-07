using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioIdentity
{
    /// <summary>
    /// A deterministic Mindbody client id for an eShop username. It is stable
    /// across restarts and is used as the client's NewId, so a retried first
    /// booking cannot create a second client.
    /// </summary>
    public static string NewClientId(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop-client:" + Normalise(username)));
        return "eshop" + Convert.ToHexString(hash)[..20].ToLowerInvariant();
    }

    public static string ClaimKey(string username, string operation, string target)
    {
        var material = string.Join('|', Normalise(username), operation, target);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string Reference(string claimKey)
        => "eshop-" + claimKey[..Math.Min(26, claimKey.Length)];

    public static string BookingId()
        => Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    private static string Normalise(string value)
        => value.Trim().ToLowerInvariant();
}
