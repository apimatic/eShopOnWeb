using System;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static byte[] Read(IConfiguration configuration)
    {
        var value = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) < 32)
            throw new InvalidOperationException("Configure Jwt:SigningKey with at least 32 bytes of secret random data.");
        return Encoding.UTF8.GetBytes(value);
    }
}
