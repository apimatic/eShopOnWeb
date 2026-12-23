using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static byte[] GetBytes(IConfiguration configuration, IHostEnvironment environment)
    {
        var key = configuration["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(key) && environment.IsDevelopment()) key = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(key) || Encoding.UTF8.GetByteCount(key) < 32 || (!environment.IsDevelopment() && key == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Configure a private Jwt:Key of at least 32 bytes outside development.");
        return Encoding.UTF8.GetBytes(key);
    }
}
