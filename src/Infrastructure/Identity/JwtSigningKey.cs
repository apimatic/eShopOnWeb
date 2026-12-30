using System;
using System.Linq;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public const string ConfigurationKey = "Jwt:SigningKey";

    public static SymmetricSecurityKey Read(IConfiguration configuration)
    {
        var sampleKey = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var configuredKey = configuration[ConfigurationKey];
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            return new SymmetricSecurityKey(sampleKey);
        }

        var key = Convert.FromBase64String(configuredKey);
        if (key.Length < 32 || key.SequenceEqual(sampleKey))
        {
            throw new InvalidOperationException("Jwt:SigningKey must be a private, base64-encoded key of at least 32 bytes.");
        }

        return new SymmetricSecurityKey(key);
    }
}
