using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public const string ConfigurationKey = "Authorization:JwtSigningKey";

    public static SymmetricSecurityKey FromConfiguration(IConfiguration configuration)
    {
        var configuredKey = configuration[ConfigurationKey];
        if (configuredKey is null)
        {
            return new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
        }

        Span<byte> decoded = new byte[configuredKey.Length];
        if (!Convert.TryFromBase64String(configuredKey, decoded, out var size) || size < 32)
        {
            throw new InvalidOperationException("Authorization:JwtSigningKey must contain at least 32 base64-encoded bytes.");
        }

        return new SymmetricSecurityKey(decoded[..size].ToArray());
    }
}
