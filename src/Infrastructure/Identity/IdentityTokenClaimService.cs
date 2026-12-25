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
    private readonly IConfiguration _configuration;

    public IdentityTokenClaimService(UserManager<ApplicationUser> userManager, IConfiguration configuration)
    {
        _userManager = userManager;
        _configuration = configuration;
    }

    public static SymmetricSecurityKey GetSigningKey(IConfiguration configuration, bool requireConfiguredKey = false)
    {
        var configuredKey = configuration["Authentication:JwtSigningKey"];
        if (string.IsNullOrWhiteSpace(configuredKey) && requireConfiguredKey)
            throw new InvalidOperationException("Configure Authentication:JwtSigningKey before enabling billing outside Development.");

        var key = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(configuredKey) ? AuthorizationConstants.JWT_SECRET_KEY : configuredKey);
        if (key.Length < 32 || (requireConfiguredKey && configuredKey == AuthorizationConstants.JWT_SECRET_KEY))
            throw new InvalidOperationException("Authentication:JwtSigningKey must be a private key of at least 32 bytes.");

        return new SymmetricSecurityKey(key);
    }

    public async Task<string> GetTokenAsync(string userName)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var key = GetSigningKey(_configuration);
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
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256Signature)
        };
        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }
}
