using System;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>The Web token issuer and PublicApi validator must share this deployment secret.</summary>
public static class JwtSigningKey
{
    public static byte[] FromConfiguration(IConfiguration configuration)
    {
        var value = configuration["Jwt:SigningKey"] ?? configuration["JWT_SIGNING_KEY"];
        if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) < 32)
            throw new InvalidOperationException("Jwt:SigningKey must be configured with at least 32 UTF-8 bytes.");
        return Encoding.UTF8.GetBytes(value);
    }
}
