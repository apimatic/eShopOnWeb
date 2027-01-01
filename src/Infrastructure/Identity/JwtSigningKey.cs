using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static string Get(IConfiguration configuration, IHostEnvironment environment)
    {
        var value = configuration["Authentication:JwtKey"];
        if (string.IsNullOrWhiteSpace(value) && environment.IsDevelopment())
            value = AuthorizationConstants.JWT_SECRET_KEY;
        if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) < 32 ||
            (!environment.IsDevelopment() && value == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Configure Authentication:JwtKey with a private key of at least 32 bytes.");
        return value;
    }
}
