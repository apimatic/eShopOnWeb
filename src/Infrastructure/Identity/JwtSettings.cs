using System;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// Use a randomly generated signing key, kept outside source control, in both hosts.
public sealed class JwtSettings
{
    private JwtSettings(string issuer, string audience, byte[] signingKey)
    {
        Issuer = issuer;
        Audience = audience;
        SigningKey = new SymmetricSecurityKey(signingKey);
    }

    public string Issuer { get; }
    public string Audience { get; }
    public SymmetricSecurityKey SigningKey { get; }

    public static JwtSettings FromConfiguration(IConfiguration configuration)
    {
        var key = configuration["Authentication:Jwt:SigningKey"];
        var issuer = configuration["Authentication:Jwt:Issuer"];
        var audience = configuration["Authentication:Jwt:Audience"];

        if (string.IsNullOrWhiteSpace(key) || Encoding.UTF8.GetByteCount(key) < 32 || key.Distinct().Count() < 8)
            throw new InvalidOperationException("Authentication:Jwt:SigningKey must be a random secret of at least 32 UTF-8 bytes with at least 8 different characters.");
        if (string.IsNullOrWhiteSpace(issuer))
            throw new InvalidOperationException("Authentication:Jwt:Issuer is required.");
        if (string.IsNullOrWhiteSpace(audience))
            throw new InvalidOperationException("Authentication:Jwt:Audience is required.");

        return new JwtSettings(issuer, audience, Encoding.UTF8.GetBytes(key));
    }
}
