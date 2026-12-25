using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class TokenSigningKey
{
    public static byte[] Resolve(IConfiguration configuration, IHostEnvironment environment)
    {
        var secret = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(secret) && environment.IsDevelopment()) secret = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < 32 ||
            (!environment.IsDevelopment() && secret == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Jwt:SigningKey must contain at least 32 bytes and must be configured outside development.");
        return Encoding.UTF8.GetBytes(secret);
    }
}
