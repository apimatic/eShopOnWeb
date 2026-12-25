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
        if (string.IsNullOrWhiteSpace(secret) && isDevelopment) secret = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < 32 ||
            (!isDevelopment && secret == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Configure Jwt:SigningKey with a strong secret of at least 32 UTF-8 bytes.");
        Bytes = Encoding.UTF8.GetBytes(secret);
    }
}
