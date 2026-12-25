using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    private const string ConfigurationKey = "Authentication:JwtSigningKey";

    public static bool HasPrivateKey(IConfiguration configuration) =>
        configuration[ConfigurationKey] is { Length: > 0 } key && key != AuthorizationConstants.JWT_SECRET_KEY;

    public static byte[] GetBytes(IConfiguration configuration)
    {
        var bytes = Encoding.UTF8.GetBytes(configuration[ConfigurationKey] ?? AuthorizationConstants.JWT_SECRET_KEY);
        if (bytes.Length < 32)
        {
            throw new InvalidOperationException("Authentication:JwtSigningKey must be at least 32 bytes.");
        }
        return bytes;
    }
}
