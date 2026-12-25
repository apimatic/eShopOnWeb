using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentityTokenClaimService : ITokenClaimsService
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly JwtSigningKey _signingKey;

    public IdentityTokenClaimService(UserManager<ApplicationUser> userManager, JwtSigningKey signingKey)
    {
        _userManager = userManager;
        _signingKey = signingKey;
    }

    public async Task<string> GetTokenAsync(string userName)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var user = await _userManager.FindByNameAsync(userName);
        if (user == null) throw new UserNotFoundException(userName);
        var roles = await _userManager.GetRolesAsync(user);
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.Name, userName),
            new Claim(ClaimTypes.NameIdentifier, await _userManager.GetUserIdAsync(user))
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims.ToArray()),
            Expires = DateTime.UtcNow.AddDays(7),
            SigningCredentials = new SigningCredentials(_signingKey.Key, SecurityAlgorithms.HmacSha256Signature)
        };
        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }
}

public sealed class JwtSigningKey
{
    private const string ConfigurationPath = "Jwt:SigningKey";
    private const int MinimumKeyBytes = 32;

    public SymmetricSecurityKey Key { get; }
    public bool UsesDemoKey { get; }

    private JwtSigningKey(byte[] keyBytes, bool usesDemoKey)
    {
        Key = new SymmetricSecurityKey(keyBytes);
        UsesDemoKey = usesDemoKey;
    }

    public static JwtSigningKey FromConfiguration(IConfiguration configuration)
    {
        var configuredKey = configuration[ConfigurationPath];
        var keyBytes = Encoding.UTF8.GetBytes(configuredKey ?? AuthorizationConstants.JWT_SECRET_KEY);
        if (configuredKey != null && (string.IsNullOrWhiteSpace(configuredKey) || keyBytes.Length < MinimumKeyBytes))
        {
            throw new InvalidOperationException($"{ConfigurationPath} must be non-blank and at least {MinimumKeyBytes} UTF-8 bytes when configured.");
        }

        return new JwtSigningKey(keyBytes, configuredKey == null || configuredKey == AuthorizationConstants.JWT_SECRET_KEY);
    }
}
