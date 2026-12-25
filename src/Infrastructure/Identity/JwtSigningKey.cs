using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public byte[] Bytes { get; }
    public JwtSigningKey(IConfiguration configuration, bool isDevelopment)
    {
        var secret = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            if (!isDevelopment) throw new InvalidOperationException("Jwt:SigningKey must be configured outside development.");
            secret = AuthorizationConstants.JWT_SECRET_KEY;
        }
        if (Encoding.UTF8.GetByteCount(secret) < 32 || (!isDevelopment && secret == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes and must not be the development key.");
        Bytes = Encoding.UTF8.GetBytes(secret);
    }
}
