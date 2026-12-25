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
    private readonly byte[] _signingKey;

    // Web also issues tokens for PublicApi. Configure the same key in both hosts.
    // The fallback preserves the existing sample behavior for other consumers.
    public IdentityTokenClaimService(UserManager<ApplicationUser> userManager)
        : this(userManager, Encoding.UTF8.GetBytes(AuthorizationConstants.JWT_SECRET_KEY))
    {
    }

    public IdentityTokenClaimService(UserManager<ApplicationUser> userManager, IConfiguration configuration)
        : this(userManager, Encoding.UTF8.GetBytes(configuration["Authentication:JwtSigningKey"] ?? AuthorizationConstants.JWT_SECRET_KEY))
    {
    }

    public IdentityTokenClaimService(UserManager<ApplicationUser> userManager, byte[] signingKey)
    {
        if (signingKey.Length < 32)
            throw new ArgumentException("The JWT signing key must be at least 32 UTF-8 bytes.", nameof(signingKey));

        _userManager = userManager;
        _signingKey = (byte[])signingKey.Clone();
    }

    public async Task<string> GetTokenAsync(string userName)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var user = await _userManager.FindByNameAsync(userName);
        if (user == null) throw new UserNotFoundException(userName);
        var roles = await _userManager.GetRolesAsync(user);
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id),
            new Claim(ClaimTypes.Name, userName)
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims.ToArray()),
            Expires = DateTime.UtcNow.AddDays(7),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(_signingKey), SecurityAlgorithms.HmacSha256Signature)
        };
        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }
}
