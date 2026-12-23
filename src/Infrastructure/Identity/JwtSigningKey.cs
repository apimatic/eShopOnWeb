using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class JwtSigningKey
{
    private JwtSigningKey(byte[] value) => Value = value;
    public byte[] Value { get; }
    public static JwtSigningKey Create(IConfiguration configuration, bool isDevelopment)
    {
        var secret = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(secret) && isDevelopment) secret = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < 32 || (!isDevelopment && secret == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Configure a unique Jwt:SigningKey of at least 32 bytes outside development.");
        return new JwtSigningKey(Encoding.UTF8.GetBytes(secret));
    }
}
