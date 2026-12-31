using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public const string ConfigurationKey = "Authentication:JwtSigningKey";

    public static byte[] GetBytes(IConfiguration configuration)
    {
        var value = configuration[ConfigurationKey] ?? AuthorizationConstants.JWT_SECRET_KEY;
        var bytes = Encoding.UTF8.GetBytes(value);
        if (string.IsNullOrWhiteSpace(value) || bytes.Length < 32)
        {
            throw new InvalidOperationException($"{ConfigurationKey} must contain at least 32 bytes.");
        }

        return bytes;
    }

    public static bool IsConfigured(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration[ConfigurationKey]) &&
        configuration[ConfigurationKey] != AuthorizationConstants.JWT_SECRET_KEY;
}
