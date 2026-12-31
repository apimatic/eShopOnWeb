using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public JwtSigningKey(byte[] value) => Value = value;
    public byte[] Value { get; }

    public static byte[] Resolve(IConfiguration configuration, bool development)
    {
        var secret = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(secret) && development) secret = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(secret) || (!development && secret == AuthorizationConstants.JWT_SECRET_KEY) || Encoding.UTF8.GetByteCount(secret) < 32)
            throw new InvalidOperationException("Jwt:SigningKey must be a private key of at least 32 UTF-8 bytes outside development.");
        return Encoding.UTF8.GetBytes(secret);
    }
}
