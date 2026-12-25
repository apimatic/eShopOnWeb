using System;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class ApiTokenSigning
{
    public const string Issuer = "eShopOnWeb";
    public const string Audience = "eShopOnWeb.PublicApi";

    public static SigningCredentials Create(IConfiguration configuration, string environment)
    {
        const string setting = "Authentication:Jwt:SigningKey";
        var value = configuration[setting];
        byte[]? key = null;
        if (string.IsNullOrWhiteSpace(value) && (environment is "Development" or "Testing"))
            key = RandomNumberGenerator.GetBytes(32);
        else if (!string.IsNullOrWhiteSpace(value))
        {
            try { key = Convert.FromBase64String(value); }
            catch (FormatException) { }
        }
        if (key is not { Length: >= 32 })
            throw new InvalidOperationException($"{setting} must be a base64-encoded random key of at least 32 bytes.");
        return new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256);
    }
}
