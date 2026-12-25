using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace PublicApiIntegrationTests
{
    public class ApiTokenHelper
    {
        public const string FakeSigningKey = "FAKE-TEST-ONLY-signing-key-1234567890-not-a-secret";
        public const string Issuer = "https://issuer.test.invalid";
        public const string Audience = "https://audience.test.invalid";

        public static string GetAdminUserToken()
        {
            string userName = "admin@microsoft.com";
            string[] roles = { "Administrators" };

            return CreateToken(userName, roles);
        }

        public static string GetNormalUserToken()
        {
            string userName = "demouser@microsoft.com";
            string[] roles = { };

            return CreateToken(userName, roles);
        }

        public static string CreateToken(string userName, string[] roles, string? issuer = Issuer,
            string? audience = Audience, string? subject = "test-user-id", string signingKey = FakeSigningKey,
            DateTime? expires = null, DateTime? notBefore = null, string algorithm = SecurityAlgorithms.HmacSha256,
            bool omitExpiration = false)
        {
            var claims = new List<Claim> { new Claim(ClaimTypes.Name, userName) };
            if (subject != null) claims.Add(new Claim(JwtRegisteredClaimNames.Sub, subject));

            foreach (var role in roles)
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }

            var key = Encoding.UTF8.GetBytes(signingKey);
            var tokenDescriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims.ToArray()),
                Issuer = issuer,
                Audience = audience,
                IssuedAt = expires.HasValue ? expires.Value.AddHours(-1) : DateTime.UtcNow,
                NotBefore = notBefore ?? (expires.HasValue ? expires.Value.AddHours(-1) : DateTime.UtcNow),
                Expires = omitExpiration ? null : expires ?? DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), algorithm)
            };
            var tokenHandler = new JwtSecurityTokenHandler { SetDefaultTimesOnTokenCreation = false };
            var token = tokenHandler.CreateToken(tokenDescriptor);
            return tokenHandler.WriteToken(token);
        }
    }
}
