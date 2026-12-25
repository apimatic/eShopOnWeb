using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static SymmetricSecurityKey Resolve(IConfiguration configuration, bool requireConfiguredKey = false)
    {
        var configured = configuration["Jwt:SigningKey"];
        if (requireConfiguredKey && (string.IsNullOrWhiteSpace(configured) || configured == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Configure a private Jwt:SigningKey before enabling Maxio billing.");

        var bytes = Encoding.UTF8.GetBytes(configured ?? AuthorizationConstants.JWT_SECRET_KEY);
        if (bytes.Length < 32 || string.IsNullOrWhiteSpace(configured ?? AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes.");
        return new SymmetricSecurityKey(bytes);
    }
}
