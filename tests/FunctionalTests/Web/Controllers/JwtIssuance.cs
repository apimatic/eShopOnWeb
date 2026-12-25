using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Microsoft.eShopWeb.FunctionalTests.Web.Controllers;

[Collection("Sequential")]
public class JwtIssuance : IClassFixture<TestApplication>
{
    private const string FakeKey = "FAKE-TEST-ONLY-signing-key-1234567890-not-a-secret";
    private const string Issuer = "https://issuer.test.invalid";
    private const string Audience = "https://audience.test.invalid";
    private readonly TestApplication _factory;

    public JwtIssuance(TestApplication factory) => _factory = factory;

    [Fact]
    public async Task WebIssuesConfiguredTokenWithStableIdentity()
    {
        using var app = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Jwt:SigningKey"] = FakeKey,
                ["Authentication:Jwt:Issuer"] = Issuer,
                ["Authentication:Jwt:Audience"] = Audience
            })));
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByNameAsync("admin@microsoft.com");
        Assert.NotNull(user);
        var token = await scope.ServiceProvider.GetRequiredService<ITokenClaimsService>().GetTokenAsync(user.UserName!);
        var principal = new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(FakeKey)),
            ValidateIssuer = true,
            ValidIssuer = Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateLifetime = true
        }, out _);
        Assert.Equal(user.Id, principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
        Assert.True(principal.IsInRole("Administrators"));
    }
}
