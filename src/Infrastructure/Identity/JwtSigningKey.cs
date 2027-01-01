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
        var value = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(value) && environment.IsDevelopment()) value = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) < 32)
            throw new InvalidOperationException("Configure Jwt:SigningKey with at least 32 bytes outside development.");
        return Encoding.UTF8.GetBytes(value);
    }
}
