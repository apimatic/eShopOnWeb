using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public const string ConfigurationKey = "Authentication:JwtSigningKey";

    public JwtSigningKey(IConfiguration configuration)
    {
        var configuredKey = configuration[ConfigurationKey];
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            Key = new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
            IsDemoKey = true;
            return;
        }

        var bytes = Convert.FromBase64String(configuredKey);
        if (bytes.Length < 32 || bytes.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)))
        {
            throw new InvalidOperationException($"{ConfigurationKey} must be a Base64-encoded secret of at least 32 bytes, not the demo key.");
        }

        Key = new SymmetricSecurityKey(bytes);
    }

    public SymmetricSecurityKey Key { get; }
    public bool IsDemoKey { get; }
}
