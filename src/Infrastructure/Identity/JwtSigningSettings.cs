using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningSettings
{
    public SymmetricSecurityKey Key { get; }
    public string? Issuer { get; }
    public string? Audience { get; }

    private JwtSigningSettings(byte[] key, bool hardened)
    {
        Key = new SymmetricSecurityKey(key);
        Issuer = hardened ? "eshop-public-api" : null;
        Audience = hardened ? "eshop-public-api" : null;
    }

    public static JwtSigningSettings FromConfiguration(IConfiguration configuration,
        bool requirePrivateKey = false, bool allowEphemeralKey = false)
    {
        var value = configuration["Jwt:SigningKey"];
        if (!string.IsNullOrWhiteSpace(value))
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(value); }
            catch (FormatException) { throw new InvalidOperationException("Jwt:SigningKey must be a base64-encoded key."); }
            if (bytes.Length < 32 || bytes.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)))
                throw new InvalidOperationException("Jwt:SigningKey must be a private random key of at least 32 bytes.");
            return new JwtSigningSettings(bytes, true);
        }

        if (!requirePrivateKey)
            return new JwtSigningSettings(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY), false);
        if (allowEphemeralKey)
            return new JwtSigningSettings(RandomNumberGenerator.GetBytes(32), true);
        throw new InvalidOperationException("Jwt:SigningKey is required when subscription billing is configured.");
    }
}
