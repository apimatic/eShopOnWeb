using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record ApiSigningKey(string Value);

// PublicApi must sign and validate with the same configured key. The Web host's
// existing token service remains unchanged.
public sealed class ApiTokenClaimsService : ITokenClaimsService
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly ApiSigningKey _key;
    public ApiTokenClaimsService(UserManager<ApplicationUser> users, ApiSigningKey key) { _users = users; _key = key; }

    public async Task<string> GetTokenAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName) ?? throw new UserNotFoundException(userName);
        var claims = new List<Claim> { new(ClaimTypes.Name, userName) };
        foreach (var role in await _users.GetRolesAsync(user)) claims.Add(new Claim(ClaimTypes.Role, role));
        var token = new JwtSecurityTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_key.Value)), SecurityAlgorithms.HmacSha256Signature)
        });
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
