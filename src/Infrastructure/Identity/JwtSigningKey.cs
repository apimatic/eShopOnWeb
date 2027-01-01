using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public byte[] Value { get; }
    public JwtSigningKey(IConfiguration configuration, bool isDevelopment)
    {
        var secret = configuration["Authentication:JwtSigningKey"];
        if (string.IsNullOrWhiteSpace(secret) && isDevelopment) secret = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < 32 || (!isDevelopment && secret == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Authentication:JwtSigningKey must be configured with at least 32 bytes outside Development.");
        Value = Encoding.UTF8.GetBytes(secret);
    }
}
