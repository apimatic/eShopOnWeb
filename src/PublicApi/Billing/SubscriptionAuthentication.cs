using System;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class SubscriptionAuthentication
{
    public const string Scheme = "SubscriptionBearer";
    public const string Policy = "SubscriptionAccount";

    public static SymmetricSecurityKey GetSigningKey(string? configuredKey)
    {
        var key = configuredKey is null ? RandomNumberGenerator.GetBytes(32) : Convert.FromBase64String(configuredKey);
        if (key.Length < 32)
        {
            throw new InvalidOperationException("Jwt:SigningKey must encode at least 32 bytes.");
        }

        return new SymmetricSecurityKey(key) { KeyId = "public-api" };
    }
}
