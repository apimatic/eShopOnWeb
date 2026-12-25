using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.AuthEndpoints;

[TestClass]
public class AuthenticateEndpoint
{
    [TestMethod]
    [DataRow("demouser@microsoft.com", AuthorizationConstants.DEFAULT_PASSWORD, true)]
    [DataRow("demouser@microsoft.com", "badpassword", false)]
    [DataRow("baduser@microsoft.com", "badpassword", false)]
    public async Task ReturnsExpectedResultGivenCredentials(string testUsername, string testPassword, bool expectedResult)
    {
        var request = new AuthenticateRequest()
        {
            Username = testUsername,
            Password = testPassword
        };
        var jsonContent = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        var response = await ProgramTest.NewClient.PostAsync("api/authenticate", jsonContent);
        response.EnsureSuccessStatusCode();
        var stringResponse = await response.Content.ReadAsStringAsync();
        var model = stringResponse.FromJson<AuthenticateResponse>();

        Assert.AreEqual(expectedResult, model!.Result);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("too-short")]
    [DataRow(AuthorizationConstants.JWT_SECRET_KEY)]
    public void RejectsMissingShortOrSampleKeyOutsideDevelopment(string? key)
    {
        using var factory = CreateFactory("Production", key);
        var exception = Assert.ThrowsException<InvalidOperationException>(() => factory.CreateClient());
        StringAssert.Contains(exception.Message, key == AuthorizationConstants.JWT_SECRET_KEY ? "sample" : "Authentication:JwtSigningKey");
    }

    [TestMethod]
    public void RejectsShortConfiguredKeyInDevelopment()
    {
        using var factory = CreateFactory("Development", "short");
        var exception = Assert.ThrowsException<InvalidOperationException>(() => factory.CreateClient());
        StringAssert.Contains(exception.Message, "32 UTF-8 bytes");
    }

    [TestMethod]
    public async Task DevelopmentFallbackAcceptsExistingSampleTokens()
    {
        using var factory = CreateFactory("Development", null);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        var response = await client.DeleteAsync("api/catalog-items/0");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, response.Headers.ToString());
    }

    [TestMethod]
    public async Task ConfiguredKeySignsAndValidatesRealIdentityTokens()
    {
        // Exactly 32 UTF-8 bytes, including a multibyte character.
        const string key = "012345678901234567890123456789é";
        using var factory = CreateFactory("Production", key);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        // Production startup must not provision the sample accounts; create test
        // identities explicitly after startup for this token-compatibility test.
        using (var seedScope = factory.Services.CreateScope())
        {
            var services = seedScope.ServiceProvider;
            var testUsers = services.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.IsNull(await testUsers.FindByNameAsync("admin@microsoft.com"));
            await AppIdentityDbContextSeed.SeedAsync(services.GetRequiredService<AppIdentityDbContext>(), testUsers,
                services.GetRequiredService<RoleManager<IdentityRole>>());
        }
        var adminToken = await Authenticate(client, "admin@microsoft.com");
        var normalToken = await Authenticate(client, "demouser@microsoft.com");

        var principal = new JwtSecurityTokenHandler().ValidateToken(adminToken, new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
            ValidateIssuer = false,
            ValidateAudience = false
        }, out _);
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var admin = await users.FindByNameAsync("admin@microsoft.com");
        Assert.IsNotNull(admin);
        Assert.AreEqual(admin.Id, principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.AreEqual("admin@microsoft.com", principal.Identity!.Name);
        Assert.IsTrue(principal.IsInRole("Administrators"));

        var secondToken = await Authenticate(client, "admin@microsoft.com");
        var secondPrincipal = new JwtSecurityTokenHandler().ValidateToken(secondToken, new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
            ValidateIssuer = false,
            ValidateAudience = false
        }, out _);
        Assert.AreEqual(admin.Id, secondPrincipal.FindFirstValue(ClaimTypes.NameIdentifier));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/catalog-items/0")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", normalToken);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.DeleteAsync("api/catalog-items/0")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("api/catalog-items/0")).StatusCode);

        // The same service is registered by Web and must issue compatible tokens when configured.
        var webConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:JwtSigningKey"] = key
        }).Build();
        var webIssuer = new IdentityTokenClaimService(users, webConfiguration);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await webIssuer.GetTokenAsync("admin@microsoft.com"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/catalog-items/0")).StatusCode);
    }

    [TestMethod]
    public async Task SharedWebRegistrationUsesConfiguredKeyAndStableIdentity()
    {
        const string key = "012345678901234567890123456789é";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:JwtSigningKey"] = key
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddIdentity<ApplicationUser, IdentityRole>().AddEntityFrameworkStores<AppIdentityDbContext>();
        services.AddScoped<ITokenClaimsService, IdentityTokenClaimService>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var user = new ApplicationUser { UserName = "admin@example.test" };
        Assert.IsTrue((await users.CreateAsync(user)).Succeeded);
        Assert.IsTrue((await roles.CreateAsync(new IdentityRole("Administrators"))).Succeeded);
        Assert.IsTrue((await users.AddToRoleAsync(user, "Administrators")).Succeeded);
        var issuer = scope.ServiceProvider.GetRequiredService<ITokenClaimsService>();
        var token = await issuer.GetTokenAsync(user.UserName);
        var principal = new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
            ValidateIssuer = false,
            ValidateAudience = false
        }, out _);
        Assert.AreEqual(user.Id, principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.AreEqual(user.UserName, principal.Identity!.Name);
        Assert.IsTrue(principal.IsInRole("Administrators"));
    }

    [TestMethod]
    public async Task NonDevelopmentIdentitySeedRejectsExistingDefaultCredentials()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddIdentity<ApplicationUser, IdentityRole>().AddEntityFrameworkStores<AppIdentityDbContext>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        await AppIdentityDbContextSeed.SeedAsync(db, users, roles, seedDemoUsers: false);
        Assert.IsNull(await users.FindByNameAsync("admin@microsoft.com"));
        await AppIdentityDbContextSeed.SeedAsync(db, users, roles);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => AppIdentityDbContextSeed.SeedAsync(db, users, roles, seedDemoUsers: false));
    }

    private static WebApplicationFactory<Program> CreateFactory(string environment, string? key) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:JwtSigningKey"] = key,
                ["UseOnlyInMemoryDatabase"] = "true"
            }));
            var databaseId = Guid.NewGuid().ToString();
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase("catalog-" + databaseId));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase("identity-" + databaseId));
            });
        });

    private static async Task<string> Authenticate(HttpClient client, string userName)
    {
        var request = new AuthenticateRequest { Username = userName, Password = AuthorizationConstants.DEFAULT_PASSWORD };
        using var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("api/authenticate", content);
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadAsStringAsync()).FromJson<AuthenticateResponse>();
        Assert.IsNotNull(result);
        Assert.IsTrue(result.Result);
        return result.Token;
    }
}
