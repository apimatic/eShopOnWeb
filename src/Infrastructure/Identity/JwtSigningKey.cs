using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    private static readonly byte[] DemoKey = Encoding.UTF8.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);

    public static SymmetricSecurityKey Resolve(IConfiguration configuration)
    {
        var configured = configuration["Jwt:SigningKey"];
        var key = string.IsNullOrWhiteSpace(configured) ? DemoKey : Encoding.UTF8.GetBytes(configured);
        if (key.Length < 32)
        {
            throw new InvalidOperationException("Jwt:SigningKey must contain at least 32 bytes.");
        }

        return new SymmetricSecurityKey(key);
    }

    public static bool IsDemo(SymmetricSecurityKey key) => key.Key.AsSpan().SequenceEqual(DemoKey);
}
