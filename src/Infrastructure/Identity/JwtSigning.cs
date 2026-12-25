using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigning
{
    public static SigningCredentials Create(IConfiguration configuration, bool requirePrivateKey = false)
    {
        var configured = configuration["Jwt:SigningKey"];
        // The sample's legacy key is public. Never accept it on an API with billing enabled.
        var bytes = string.IsNullOrWhiteSpace(configured)
            ? requirePrivateKey ? RandomNumberGenerator.GetBytes(32) : Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)
            : Convert.FromBase64String(configured);

        if (bytes.Length < 32 || (requirePrivateKey && bytes.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY))))
            throw new InvalidOperationException("Jwt:SigningKey must be a private, base64-encoded key of at least 32 bytes.");

        return new SigningCredentials(new SymmetricSecurityKey(bytes), SecurityAlgorithms.HmacSha256Signature);
    }
}
