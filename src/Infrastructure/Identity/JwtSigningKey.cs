using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public JwtSigningKey(IConfiguration configuration)
    {
        var secret = configuration["Jwt:SigningKey"];
        IsPrivate = !string.IsNullOrWhiteSpace(secret) && secret != AuthorizationConstants.JWT_SECRET_KEY;
        if (IsPrivate && Encoding.UTF8.GetByteCount(secret!) < 32)
        {
            throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes.");
        }
        Key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(IsPrivate ? secret! : AuthorizationConstants.JWT_SECRET_KEY));
    }

    public bool IsPrivate { get; }
    public SecurityKey Key { get; }
}
