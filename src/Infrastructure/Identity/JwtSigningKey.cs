using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public JwtSigningKey(IConfiguration configuration, bool requirePrivateKey = false)
    {
        var configuredKey = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            Key = new SymmetricSecurityKey(requirePrivateKey
                ? RandomNumberGenerator.GetBytes(32)
                : Encoding.UTF8.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
            return;
        }

        var keyBytes = Encoding.UTF8.GetBytes(configuredKey);
        if (keyBytes.Length < 32 || (requirePrivateKey && configuredKey == AuthorizationConstants.JWT_SECRET_KEY))
        {
            throw new InvalidOperationException("Jwt:SigningKey must be a private signing key of at least 32 bytes.");
        }

        Key = new SymmetricSecurityKey(keyBytes);
    }

    public SymmetricSecurityKey Key { get; }
}
