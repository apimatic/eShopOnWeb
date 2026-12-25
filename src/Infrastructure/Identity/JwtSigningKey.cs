using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigningKey
{
    public static SymmetricSecurityKey FromConfiguration(IConfiguration config, bool required = false)
    {
        var value = config["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(value) && !required)
            return new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));

        Span<byte> buffer = stackalloc byte[128];
        if (value == null || !Convert.TryFromBase64String(value, buffer, out var length) || length < 32)
            throw new InvalidOperationException("Jwt:SigningKey must be a Base64-encoded secure random key of 32–128 bytes.");
        return new SymmetricSecurityKey(buffer[..length].ToArray());
    }
}
