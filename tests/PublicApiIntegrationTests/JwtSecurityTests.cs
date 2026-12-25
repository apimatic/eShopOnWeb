using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
[DoNotParallelize]
public class JwtSecurityTests
{
    private static string RandomKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static IConfiguration Configuration(string? key = null, string? issuer = null, string? audience = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:SigningKey"] = key,
            ["Jwt:Issuer"] = issuer,
            ["Jwt:Audience"] = audience
        }).Build();

    [TestMethod]
    public void SigningKeyIsRequiredAndDemoKeyIsForbiddenOutsideDevelopmentAndTesting()
    {
        var production = new TestEnvironment();
        Assert.ThrowsException<InvalidOperationException>(() => JwtSettings.Create(Configuration(), production));
        Assert.ThrowsException<InvalidOperationException>(() => JwtSettings.Create(Configuration(AuthorizationConstants.JWT_SECRET_KEY), production));
        Assert.ThrowsException<InvalidOperationException>(() => JwtSettings.Create(Configuration("short"), production));
        Assert.ThrowsException<InvalidOperationException>(() => JwtSettings.Create(Configuration(RandomKey(), ""), production));
        Assert.ThrowsException<InvalidOperationException>(() => JwtSettings.Create(Configuration(RandomKey(), audience: " "), production));
        Assert.IsNotNull(JwtSettings.Create(Configuration(RandomKey()), production));
        Assert.ThrowsException<InvalidOperationException>(() => JwtSettings.Create(Configuration(), new TestEnvironment { EnvironmentName = "Docker" }));
        Assert.IsNotNull(JwtSettings.Create(Configuration(), new TestEnvironment { EnvironmentName = "Development" }));
        Assert.IsNotNull(JwtSettings.Create(Configuration(), new TestEnvironment { EnvironmentName = "Testing" }));
    }

    private sealed class ScopedJwtEnvironment : IDisposable
    {
        private readonly Dictionary<string, string?> _previous = new();

        public ScopedJwtEnvironment(string key, string issuer, string audience)
        {
            var values = new Dictionary<string, string>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Jwt__SigningKey"] = key,
                ["Jwt__Issuer"] = issuer,
                ["Jwt__Audience"] = audience
            };
            foreach (var entry in values)
            {
                _previous[entry.Key] = Environment.GetEnvironmentVariable(entry.Key);
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
            }
        }

        public void Dispose()
        {
            foreach (var entry in _previous)
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
        }
    }

    private static WebApplicationFactory<Program> CreateApplication(string environment) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            var catalogDatabase = Guid.NewGuid().ToString();
            var identityDatabase = Guid.NewGuid().ToString();
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(catalogDatabase));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(identityDatabase));
            });
        });

    [TestMethod]
    public async Task ConfiguredTokensAreIssuedWithStableIdentityAndValidatedByApi()
    {
        var key = RandomKey();
        const string issuer = "test-issuer";
        const string audience = "test-audience";
        using var environment = new ScopedJwtEnvironment(key, issuer, audience);
        using var app = CreateApplication("Testing");
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var login = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = "admin@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        login.EnsureSuccessStatusCode();
        var auth = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsNotNull(auth);
        Assert.IsTrue(auth.Result);

        var handler = new JwtSecurityTokenHandler();
        var principal = handler.ValidateToken(auth.Token, new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true
        }, out _);
        using var scope = app.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByNameAsync("admin@microsoft.com");
        Assert.IsNotNull(user);
        Assert.AreEqual(user.Id, principal.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        Assert.IsTrue(principal.IsInRole("Administrators"));
        Assert.AreEqual(SecurityAlgorithms.HmacSha256, handler.ReadJwtToken(auth.Token).Header.Alg);
        using (var request = new HttpRequestMessage(HttpMethod.Delete, "/api/catalog-items/0"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, response.Headers.WwwAuthenticate.ToString());
        }

        Assert.AreEqual(HttpStatusCode.Unauthorized, await CallProtectedEndpoint(client, Token(RandomKey(), issuer, audience)));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await CallProtectedEndpoint(client, Token(key, "wrong-issuer", audience)));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await CallProtectedEndpoint(client, Token(key, issuer, "wrong-audience")));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await CallProtectedEndpoint(client, Token(key, null, audience)));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await CallProtectedEndpoint(client, Token(key, issuer, null)));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await CallProtectedEndpoint(client, Token(key, issuer, audience, expired: true)));
    }

    [TestMethod]
    public async Task ProductionDoesNotSeedKnownDemoAccountsOrRoles()
    {
        using var environment = new ScopedJwtEnvironment(RandomKey(), "test-issuer", "test-audience");
        using var app = CreateApplication("Production");
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Assert.AreEqual("Production", app.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        Assert.IsNull(await users.FindByNameAsync("admin@microsoft.com"));
        Assert.IsNull(await users.FindByNameAsync("demouser@microsoft.com"));
        Assert.IsFalse(await roles.RoleExistsAsync("Administrators"));
    }

    private static string Token(string key, string? issuer, string? audience, bool expired = false)
    {
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "Administrators") }),
            IssuedAt = DateTime.UtcNow.AddHours(-2),
            NotBefore = DateTime.UtcNow.AddHours(-2),
            Expires = DateTime.UtcNow.AddHours(expired ? -1 : 1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256)
        };
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    private static async Task<HttpStatusCode> CallProtectedEndpoint(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/catalog-items/0");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
