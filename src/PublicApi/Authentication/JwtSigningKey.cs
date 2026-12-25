using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.PublicApi.Authentication;

public sealed class JwtSigningKey
{
    private const int MinimumKeyBytes = 32;

    private JwtSigningKey(byte[] key) => Key = new SymmetricSecurityKey(key);

    public SymmetricSecurityKey Key { get; }

    public static JwtSigningKey Create(IConfiguration configuration, IHostEnvironment environment)
    {
        var secret = configuration["Authentication:JwtSigningKey"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            if (environment.IsDevelopment())
            {
                return new JwtSigningKey(RandomNumberGenerator.GetBytes(MinimumKeyBytes));
            }

            throw new InvalidOperationException("Authentication:JwtSigningKey must be configured outside Development.");
        }

        var key = Encoding.UTF8.GetBytes(secret);
        if (key.Length < MinimumKeyBytes ||
            secret == AuthorizationConstants.JWT_SECRET_KEY ||
            secret == AuthorizationConstants.AUTH_KEY)
        {
            throw new InvalidOperationException("Authentication:JwtSigningKey must be a unique secret of at least 32 UTF-8 bytes; use a randomly generated key.");
        }

        return new JwtSigningKey(key);
    }
}
