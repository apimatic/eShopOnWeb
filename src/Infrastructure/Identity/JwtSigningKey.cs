using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public const string ConfigurationKey = "Authentication:JwtSigningKey";

    public static SymmetricSecurityKey FromConfiguration(IConfiguration configuration)
    {
        var value = configuration[ConfigurationKey];
        if (string.IsNullOrWhiteSpace(value))
        {
            return new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
        }

        var bytes = new byte[32];
        if (!Convert.TryFromBase64String(value, bytes, out var length) || length != bytes.Length)
        {
            throw new InvalidOperationException($"{ConfigurationKey} must contain 32 base64-encoded random bytes.");
        }

        return new SymmetricSecurityKey(bytes);
    }
}
