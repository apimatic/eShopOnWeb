using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class IdentityTokenSigningKey
{
    public static SymmetricSecurityKey Create(IConfiguration configuration, bool billingEnabled = false)
    {
        var configured = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            return new SymmetricSecurityKey(billingEnabled
                ? RandomNumberGenerator.GetBytes(32)
                : Encoding.UTF8.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
        }

        var key = Encoding.UTF8.GetBytes(configured);
        if (key.Length < 32 || configured == AuthorizationConstants.JWT_SECRET_KEY)
        {
            throw new InvalidOperationException("Jwt:SigningKey must contain at least 32 bytes and differ from the demo key.");
        }

        return new SymmetricSecurityKey(key);
    }
}
