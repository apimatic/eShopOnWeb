using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests;

public class JwtSigningKeyTests
{
    private const string ConfiguredKey = "a-valid-test-signing-key-at-least-32-bytes";

    private static JwtSigningKey CreateKey(string environment, string? key = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [JwtSigningKey.ConfigurationKey] = key
        }).Build();
        return JwtSigningKey.Create(configuration, environment);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    [InlineData("Testing")]
    public void MissingKeyUsesSameProcessKeyInAllowedEnvironments(string environment)
    {
        Assert.Equal(CreateKey(environment).SigningKey.Key, CreateKey(environment).SigningKey.Key);
        Assert.Equal(32, CreateKey(environment).SigningKey.Key.Length);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Docker")]
    public void MissingKeyFailsOutsideDevelopmentAndTests(string environment)
    {
        Assert.Throws<InvalidOperationException>(() => CreateKey(environment));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void ShortConfiguredKeyFails(string environment)
    {
        Assert.Throws<InvalidOperationException>(() => CreateKey(environment, "too-short"));
    }

    [Fact]
    public void BlankConfiguredKeyIsRejectedEvenInDevelopment()
    {
        Assert.Throws<InvalidOperationException>(() => CreateKey("Development", new string(' ', 32)));
    }

    [Fact]
    public void ConfiguredKeyUsesUtf8Bytes()
    {
        var configuredKey = new string('é', 16);
        Assert.Equal(Encoding.UTF8.GetBytes(configuredKey), CreateKey("Production", configuredKey).SigningKey.Key);
    }

    [Fact]
    public async Task IssuedTokenHasIdNameAndRolesAndRequiresCorrectKey()
    {
        var store = Substitute.For<IUserStore<ApplicationUser>>();
        var manager = Substitute.For<UserManager<ApplicationUser>>(store, null, null, null, null, null, null, null, null);
        var user = new ApplicationUser { Id = "user-123", UserName = "alice" };
        manager.FindByNameAsync("alice").Returns(user);
        manager.GetUserIdAsync(user).Returns(user.Id);
        manager.GetRolesAsync(user).Returns(new List<string> { "Administrators", "Customers" });
        var key = CreateKey("Production", ConfiguredKey);
        var token = await new IdentityTokenClaimService(manager, key).GetTokenAsync("alice");
        var handler = new JwtSecurityTokenHandler();
        TokenValidationParameters Parameters(JwtSigningKey signingKey) => new()
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKey.SigningKey
        };

        var principal = handler.ValidateToken(token, Parameters(CreateKey("Production", ConfiguredKey)), out _);
        Assert.Equal("user-123", principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("alice", principal.Identity!.Name);
        Assert.True(principal.IsInRole("Administrators"));
        Assert.True(principal.IsInRole("Customers"));
        Assert.ThrowsAny<SecurityTokenException>(() => handler.ValidateToken(token, Parameters(CreateKey("Production", "another-test-signing-key-at-least-32-bytes")), out _));
    }
}
