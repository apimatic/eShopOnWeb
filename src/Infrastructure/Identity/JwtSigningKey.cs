using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed record TokenSigningKey(byte[] Value);

public static class JwtSigningKey
{
    public static byte[] Get(IConfiguration configuration, bool isDevelopment)
    {
        var secret = configuration["Authentication:JwtSigningKey"];
        if (string.IsNullOrEmpty(secret) && isDevelopment) secret = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrEmpty(secret) || Encoding.UTF8.GetByteCount(secret) < 32)
            throw new InvalidOperationException("Configure Authentication:JwtSigningKey with at least 32 UTF-8 bytes.");
        return Encoding.UTF8.GetBytes(secret);
    }
}
