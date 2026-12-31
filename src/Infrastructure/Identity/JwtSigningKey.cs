using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static byte[] Read(IConfiguration configuration, out bool usesDemoKey)
    {
        var configuredKey = configuration["Jwt:SigningKey"];
        usesDemoKey = string.IsNullOrWhiteSpace(configuredKey);
        if (usesDemoKey)
        {
            return Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        }

        var key = Encoding.UTF8.GetBytes(configuredKey!);
        if (key.Length < 32 || configuredKey == AuthorizationConstants.JWT_SECRET_KEY)
        {
            throw new InvalidOperationException("Jwt:SigningKey must be a private signing key of at least 32 bytes.");
        }

        return key;
    }
}
