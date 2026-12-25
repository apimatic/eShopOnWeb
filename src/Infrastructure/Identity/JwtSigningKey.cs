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
        if (string.IsNullOrWhiteSpace(configured))
        {
            if (!environment.IsDevelopment()) throw new InvalidOperationException("Configure Jwt:Key outside development.");
            configured = AuthorizationConstants.JWT_SECRET_KEY;
        }
        var bytes = Encoding.UTF8.GetBytes(configured);
        if (bytes.Length < 32) throw new InvalidOperationException("Jwt:Key must contain at least 32 UTF-8 bytes.");
        return bytes;
    }
}
