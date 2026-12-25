using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static byte[] Get(IConfiguration configuration, bool allowDevelopmentDefault)
    {
        var secret = configuration["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            if (!allowDevelopmentDefault)
                throw new InvalidOperationException("Configure a private Jwt:Key outside development.");
            secret = AuthorizationConstants.JWT_SECRET_KEY;
        }
        if (!allowDevelopmentDefault && string.Equals(secret, AuthorizationConstants.JWT_SECRET_KEY, StringComparison.Ordinal))
            throw new InvalidOperationException("The example JWT key cannot be used outside development.");
        var key = Encoding.UTF8.GetBytes(secret);
        if (key.Length < 32) throw new InvalidOperationException("Jwt:Key must contain at least 32 UTF-8 bytes.");
        return key;
    }
}
