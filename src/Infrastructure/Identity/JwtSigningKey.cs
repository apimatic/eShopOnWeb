using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static byte[] Get(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(configured) && environment.IsDevelopment()) configured = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(configured) || Encoding.UTF8.GetByteCount(configured) < 32 ||
            (!environment.IsDevelopment() && configured == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Configure a private Jwt:Key of at least 32 bytes outside development.");
        return Encoding.UTF8.GetBytes(configured);
    }
}
