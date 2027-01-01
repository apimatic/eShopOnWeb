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
    private readonly SymmetricSecurityKey _signingKey;

    public IdentityTokenClaimService(UserManager<ApplicationUser> userManager, IConfiguration configuration,
        SymmetricSecurityKey? signingKey = null)
    {
        _userManager = userManager;
        _signingKey = signingKey ?? GetConfiguredSigningKey(configuration) ?? LegacySigningKey;
    }

    public static SymmetricSecurityKey LegacySigningKey { get; } =
        new(Encoding.UTF8.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));

    public static SymmetricSecurityKey? GetConfiguredSigningKey(IConfiguration configuration)
    {
        var value = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var key = Encoding.UTF8.GetBytes(value);
        if (key.Length < 32 || value == AuthorizationConstants.JWT_SECRET_KEY)
        {
            throw new InvalidOperationException("Jwt:SigningKey must be a private key of at least 32 bytes.");
        }

        return new SymmetricSecurityKey(key);
    }

    public async Task<string> GetTokenAsync(string userName)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var user = await _userManager.FindByNameAsync(userName);
        if (user == null) throw new UserNotFoundException(userName);
        var roles = await _userManager.GetRolesAsync(user);
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, userName),
            new(ClaimTypes.NameIdentifier, user.Id)
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims.ToArray()),
            Expires = DateTime.UtcNow.AddDays(7),
            SigningCredentials = new SigningCredentials(_signingKey, SecurityAlgorithms.HmacSha256Signature)
        };
        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }
}
