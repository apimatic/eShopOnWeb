using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public const string ConfigurationKey = "Authentication:JwtSigningKey";

    public JwtSigningKey(string? configuredKey, bool useEphemeralKey = false)
    {
        var bytes = !string.IsNullOrWhiteSpace(configuredKey) ? Encoding.UTF8.GetBytes(configuredKey)
            : useEphemeralKey ? RandomNumberGenerator.GetBytes(32)
            : Encoding.UTF8.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        if (bytes.Length < 32)
            throw new InvalidOperationException($"{ConfigurationKey} must be at least 32 UTF-8 bytes.");
        if (!string.IsNullOrWhiteSpace(configuredKey) && configuredKey == AuthorizationConstants.JWT_SECRET_KEY)
            throw new InvalidOperationException($"{ConfigurationKey} cannot use the reference application's sample key.");
        Key = new SymmetricSecurityKey(bytes);
    }

    public SymmetricSecurityKey Key { get; }
}
