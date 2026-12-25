using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static byte[] FromConfiguration(IConfiguration configuration)
    {
        var value = configuration["Jwt:SigningKey"];
        try
        {
            var bytes = Convert.FromBase64String(value ?? "");
            if (bytes.Length >= 32) return bytes;
        }
        catch (FormatException) { }
        throw new InvalidOperationException("Jwt:SigningKey must be base64 encoding at least 32 random bytes.");
    }
}
