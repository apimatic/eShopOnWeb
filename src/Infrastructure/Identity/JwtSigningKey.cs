using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    private const string ConfigurationKey = "Authentication:JwtSigningKey";

    public static bool IsConfigured(IConfiguration configuration)
    {
        var key = configuration[ConfigurationKey];
        return !string.IsNullOrWhiteSpace(key) && key != AuthorizationConstants.JWT_SECRET_KEY;
    }

    public static byte[] GetBytes(IConfiguration configuration)
    {
        var key = Encoding.UTF8.GetBytes(IsConfigured(configuration)
            ? configuration[ConfigurationKey]!
            : AuthorizationConstants.JWT_SECRET_KEY);
        if (key.Length < 32)
        {
            throw new InvalidOperationException("Authentication:JwtSigningKey must contain at least 32 bytes.");
        }

        return key;
    }
}
