using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioUserResolverTests
{
    // UserManager's constructor null-checks its store; the rest of its
    // dependencies are irrelevant because the lookups are stubbed.
    private static UserManager<ApplicationUser> CreateUserManager() =>
        Substitute.For<UserManager<ApplicationUser>>(
            Substitute.For<IUserStore<ApplicationUser>>(),
            null, null, null, null, null, null, null, null);

    private static ApplicationUser Demouser(string id = "user-id-1") => new()
    {
        Id = id,
        UserName = "demouser@microsoft.com",
        Email = "demouser@microsoft.com",
    };

    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, authenticationType: "Bearer"));

    [Fact]
    public async Task UnauthenticatedPrincipalResolvesToNull()
    {
        var userManager = CreateUserManager();
        var resolver = new MaxioUserResolver(userManager);

        var profile = await resolver.ResolveAsync(new ClaimsPrincipal(new ClaimsIdentity()));

        Assert.Null(profile);
    }

    [Fact]
    public async Task ResolvesByIdClaimWhenPresent()
    {
        var userManager = CreateUserManager();
        userManager.FindByIdAsync("user-id-1").Returns(Demouser());

        var principal = Principal(
            new Claim(ClaimTypes.NameIdentifier, "user-id-1"),
            new Claim(ClaimTypes.Name, "demouser@microsoft.com"));

        var profile = await new MaxioUserResolver(userManager).ResolveAsync(principal);

        Assert.NotNull(profile);
        Assert.Equal("user-id-1", profile!.UserId);
        Assert.Equal("eshop-user-id-1", profile.CustomerReference);
        Assert.Equal("demouser@microsoft.com", profile.Email);
        await userManager.DidNotReceive().FindByNameAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task FallsBackToUserNameClaimForOlderTokens()
    {
        var userManager = CreateUserManager();
        userManager.FindByNameAsync("demouser@microsoft.com").Returns(Demouser());

        var principal = Principal(new Claim(ClaimTypes.Name, "demouser@microsoft.com"));

        var profile = await new MaxioUserResolver(userManager).ResolveAsync(principal);

        Assert.NotNull(profile);
        Assert.Equal("user-id-1", profile!.UserId);
        Assert.Equal("eshop-user-id-1", profile.CustomerReference);
    }

    [Fact]
    public async Task UnknownUserResolvesToNull()
    {
        var userManager = CreateUserManager();
        userManager.FindByNameAsync(Arg.Any<string>()).Returns((ApplicationUser?)null);

        var principal = Principal(new Claim(ClaimTypes.Name, "ghost@microsoft.com"));

        var profile = await new MaxioUserResolver(userManager).ResolveAsync(principal);

        Assert.Null(profile);
    }

    [Theory]
    [InlineData("john.doe@example.com", "John", "Doe")]
    [InlineData("john_smith-jones@example.com", "John", "Smith Jones")]
    [InlineData("demouser@microsoft.com", "Demouser", "Demouser")]
    public async Task CustomerNameIsDerivedFromTheAccountEmail(string email, string expectedFirst, string expectedLast)
    {
        var userManager = CreateUserManager();
        var user = Demouser();
        user.Email = email;
        user.UserName = email;
        userManager.FindByNameAsync(email).Returns(user);

        var principal = Principal(new Claim(ClaimTypes.Name, email));

        var profile = await new MaxioUserResolver(userManager).ResolveAsync(principal);

        Assert.NotNull(profile);
        Assert.Equal(expectedFirst, profile!.FirstName);
        Assert.Equal(expectedLast, profile.LastName);
    }
}