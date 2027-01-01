using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public byte[] Key { get; }
    public JwtSigningKey(IConfiguration configuration, bool isDevelopment)
    {
        var value = configuration["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(value) && isDevelopment) value = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) < 32 ||
            (!isDevelopment && value == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Configure a private Jwt:Key of at least 32 bytes.");
        Key = Encoding.UTF8.GetBytes(value);
    }
}
