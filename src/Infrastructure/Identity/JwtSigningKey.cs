using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static SymmetricSecurityKey FromConfiguration(IConfiguration configuration, bool billingEnabled = false)
    {
        var configuredKey = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            return new SymmetricSecurityKey(billingEnabled
                ? RandomNumberGenerator.GetBytes(32)
                : Encoding.UTF8.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
        }

        var key = Encoding.UTF8.GetBytes(configuredKey);
        if (key.Length < 32 || configuredKey == AuthorizationConstants.JWT_SECRET_KEY)
        {
            throw new InvalidOperationException("Jwt:SigningKey must use a private key of at least 32 bytes.");
        }

        return new SymmetricSecurityKey(key);
    }
}
