using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigning
{
    public const string ConfigurationKey = "Jwt:SigningKey";

    public static SigningCredentials Create(string? configuredKey, bool protectBilling = false)
    {
        // Keep the existing reference-app default only when billing is not configured.
        var demoKey = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var key = configuredKey is null
            ? (protectBilling ? RandomNumberGenerator.GetBytes(32) : demoKey)
            : Convert.FromBase64String(configuredKey);
        if (key.Length < 32 || (protectBilling && key.AsSpan().SequenceEqual(demoKey)))
        {
            throw new InvalidOperationException("Jwt:SigningKey must be a Base64-encoded key of at least 32 bytes and not the demo key for billing.");
        }
        return new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature);
    }
}
