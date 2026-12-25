using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public static class JwtSigning
{
    public static SigningCredentials CreateCredentials(IConfiguration configuration,
        bool requirePrivateKey = false, bool allowEphemeralKey = false)
    {
        var configuredKey = configuration["Jwt:SigningKey"];
        byte[] key;
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            try { key = Convert.FromBase64String(configuredKey); }
            catch (FormatException) { throw new InvalidOperationException("Jwt:SigningKey must be Base64."); }
            if (key.Length < 32) throw new InvalidOperationException("Jwt:SigningKey must contain at least 32 bytes.");
        }
        else if (requirePrivateKey)
        {
            if (!allowEphemeralKey) throw new InvalidOperationException("Configure Jwt:SigningKey before enabling subscription billing.");
            key = RandomNumberGenerator.GetBytes(32);
        }
        else
        {
            // Preserve the reference app's existing demo mode when billing is not configured.
            key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        }

        return new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature);
    }
}
