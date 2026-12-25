using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static byte[] Resolve(IConfiguration configuration, IHostEnvironment environment)
    {
        var value = configuration["Jwt:Key"];
        if (string.IsNullOrEmpty(value) && (environment.IsDevelopment() || environment.IsEnvironment("Testing")))
            value = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) < 32 ||
            (!environment.IsDevelopment() && !environment.IsEnvironment("Testing") && value == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Configure a private Jwt:Key of at least 32 UTF-8 bytes outside development.");
        return Encoding.UTF8.GetBytes(value);
    }
}
