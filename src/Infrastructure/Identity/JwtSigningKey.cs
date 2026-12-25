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
        var secret = configuration["Authentication:JwtKey"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            if (!environment.IsDevelopment())
                throw new InvalidOperationException("Authentication:JwtKey must be configured outside Development.");
            secret = AuthorizationConstants.JWT_SECRET_KEY;
        }
        var key = Encoding.UTF8.GetBytes(secret);
        if (key.Length < 32) throw new InvalidOperationException("Authentication:JwtKey must contain at least 32 UTF-8 bytes.");
        return key;
    }
}
