using System;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSettings
{
    public const string DefaultIssuer = "eShopWeb";
    public const string DefaultAudience = "eShopWeb.PublicApi";

    private JwtSettings(string signingKey, string issuer, string audience)
    {
        SigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));
        Issuer = issuer;
        Audience = audience;
    }

    public SymmetricSecurityKey SigningKey { get; }
    public string Issuer { get; }
    public string Audience { get; }

    public static bool IsDemoEnvironment(IHostEnvironment environment) =>
        environment.IsDevelopment() || environment.IsEnvironment("Testing");

    public static JwtSettings Create(IConfiguration configuration, IHostEnvironment environment)
    {
        var signingKey = configuration["Jwt:SigningKey"];
        var demoEnvironment = IsDemoEnvironment(environment);
        if (string.IsNullOrWhiteSpace(signingKey))
        {
            if (!demoEnvironment)
                throw new InvalidOperationException("Jwt:SigningKey must be configured outside Development and Testing.");

            // INSECURE: public demo key, allowed only in Development and Testing.
            signingKey = AuthorizationConstants.JWT_SECRET_KEY;
        }

        if (!demoEnvironment && signingKey == AuthorizationConstants.JWT_SECRET_KEY)
            throw new InvalidOperationException("The public demo JWT signing key cannot be used outside Development and Testing.");
        if (Encoding.UTF8.GetByteCount(signingKey) < 32)
            throw new InvalidOperationException("Jwt:SigningKey must be at least 32 UTF-8 bytes; use a cryptographically random key.");

        var issuer = configuration["Jwt:Issuer"] ?? DefaultIssuer;
        var audience = configuration["Jwt:Audience"] ?? DefaultAudience;
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience))
            throw new InvalidOperationException("Jwt:Issuer and Jwt:Audience must not be empty.");

        return new JwtSettings(signingKey, issuer, audience);
    }
}
