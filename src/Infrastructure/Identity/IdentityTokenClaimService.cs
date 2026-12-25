using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentityTokenClaimService : ITokenClaimsService
{
    private readonly UserManager<ApplicationUser> _userManager;

    private readonly SymmetricSecurityKey _signingKey;

    public IdentityTokenClaimService(UserManager<ApplicationUser> userManager, SymmetricSecurityKey signingKey)
    {
        _userManager = userManager;
        _signingKey = signingKey;
    }

    public static SymmetricSecurityKey CreateSigningKey(string? configuredKey, bool requirePrivateKey = false)
    {
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            return new SymmetricSecurityKey(requirePrivateKey
                ? System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)
                : Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
        }

        var bytes = Convert.FromBase64String(configuredKey);
        if (bytes.Length < 32 || bytes.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)))
        {
            throw new InvalidOperationException("Authentication:JwtSigningKey must be a private base64-encoded key of at least 32 bytes.");
        }

        return new SymmetricSecurityKey(bytes);
    }

    public async Task<string> GetTokenAsync(string userName)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var user = await _userManager.FindByNameAsync(userName);
        if (user == null) throw new UserNotFoundException(userName);
        var roles = await _userManager.GetRolesAsync(user);
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, user.UserName ?? userName),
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
