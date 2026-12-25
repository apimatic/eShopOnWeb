using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>Signing key shared by the token issuer and JWT bearer validation.</summary>
public sealed class JwtSigningKey
{
    public const string ConfigurationKey = "Jwt:SigningKey";
    private const int MinimumKeyBytes = 32;
    private static readonly byte[] DevelopmentKey = RandomNumberGenerator.GetBytes(MinimumKeyBytes);

    private JwtSigningKey(byte[] key)
    {
        SigningKey = new SymmetricSecurityKey(key);
    }

    public SymmetricSecurityKey SigningKey { get; }

    public static JwtSigningKey Create(IConfiguration configuration, string environmentName)
    {
        var configuredKey = configuration[ConfigurationKey];
        if (string.IsNullOrEmpty(configuredKey))
        {
            if (string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(environmentName, "Test", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase))
            {
                return new JwtSigningKey(DevelopmentKey);
            }

            throw new InvalidOperationException($"A JWT signing key must be configured using {ConfigurationKey}.");
        }

        var key = Encoding.UTF8.GetBytes(configuredKey);
        if (string.IsNullOrWhiteSpace(configuredKey) || key.Length < MinimumKeyBytes)
        {
            throw new InvalidOperationException($"{ConfigurationKey} must be non-blank and at least {MinimumKeyBytes} UTF-8 bytes.");
        }

        return new JwtSigningKey(key);
    }
}
