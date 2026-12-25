using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class IdentityTokenSigningKey
{
    public const string ConfigurationKey = "Authentication:SigningKey";

    public IdentityTokenSigningKey(string? configuredKey, bool useEphemeralKey = false)
    {
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            var bytes = Encoding.UTF8.GetBytes(configuredKey);
            if (bytes.Length < 32 || configuredKey == AuthorizationConstants.JWT_SECRET_KEY)
            {
                throw new InvalidOperationException($"{ConfigurationKey} must be a private key of at least 32 bytes.");
            }

            Key = new SymmetricSecurityKey(bytes);
        }
        else if (useEphemeralKey)
        {
            Key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        }
        else
        {
            Key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
            IsDemoKey = true;
        }
    }

    public SymmetricSecurityKey Key { get; }
    public bool IsDemoKey { get; }
}
