using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static SymmetricSecurityKey Get(IConfiguration configuration, bool requireConfigured = false)
    {
        var configured = configuration["Authentication:JwtSigningKey"];
        if (string.IsNullOrWhiteSpace(configured) || configured == AuthorizationConstants.JWT_SECRET_KEY)
        {
            if (requireConfigured)
                throw new InvalidOperationException("Set Authentication:JwtSigningKey before enabling billing outside Development.");
            configured = AuthorizationConstants.JWT_SECRET_KEY;
        }

        var bytes = Encoding.UTF8.GetBytes(configured);
        if (bytes.Length < 32)
            throw new InvalidOperationException("Authentication:JwtSigningKey must be at least 32 bytes.");

        return new SymmetricSecurityKey(bytes);
    }
}
