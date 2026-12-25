using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static SymmetricSecurityKey Create(IConfiguration configuration, bool billingEnabled = false, bool development = false)
    {
        var configured = configuration["Authentication:JwtSigningKey"];
        if (!string.IsNullOrEmpty(configured))
        {
            if (Encoding.UTF8.GetByteCount(configured) < 32 || configured == AuthorizationConstants.JWT_SECRET_KEY)
                throw new InvalidOperationException("Authentication:JwtSigningKey must be a private key of at least 32 bytes.");
            return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configured));
        }

        // Keep the existing demo behavior without billing, but never accept its public key for billing.
        if (!billingEnabled) return new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
        if (development) return new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        throw new InvalidOperationException("Configure Authentication:JwtSigningKey before enabling subscription billing.");
    }
}
