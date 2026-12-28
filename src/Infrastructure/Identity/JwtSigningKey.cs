using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtKeyMaterial(byte[] bytes)
{
    public byte[] Bytes { get; } = bytes;
}

public static class JwtSigningKey
{
    public static byte[] Get(IConfiguration configuration, bool isDevelopment)
    {
        var value = configuration["Authentication:JwtSigningKey"];
        if (string.IsNullOrWhiteSpace(value) && isDevelopment)
            value = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) < 32 ||
            (!isDevelopment && value == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Authentication:JwtSigningKey must be a private signing key of at least 32 bytes.");
        return Encoding.UTF8.GetBytes(value);
    }
}
