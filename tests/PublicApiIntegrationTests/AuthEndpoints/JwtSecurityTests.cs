using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.AuthEndpoints;

[TestClass]
public class JwtSecurityTests
{
    private const string Admin = "admin@microsoft.com";
    private static readonly string[] AdminRoles = { "Administrators" };

    [TestMethod]
    public async Task IssuedTokenContainsStableIdentityAndAuthorizesBearerRequests()
    {
        var first = await Login();
        var second = await Login();
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(first);
        var secondJwt = new JwtSecurityTokenHandler().ReadJwtToken(second);
        using var scope = ProgramTest.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByNameAsync(Admin);
        Assert.IsNotNull(user);
        var userId = await users.GetUserIdAsync(user);

        Assert.AreEqual(userId, jwt.Subject);
        Assert.AreEqual(userId, secondJwt.Subject);
        Assert.AreEqual(Admin, jwt.Claims.Single(c => c.Type == JwtRegisteredClaimNames.UniqueName).Value);
        Assert.IsTrue(jwt.Claims.Any(c => c.Type == "role" && c.Value == "Administrators"));
        Assert.AreEqual(ApiTokenHelper.Issuer, jwt.Issuer);
        Assert.IsTrue(jwt.Audiences.Contains(ApiTokenHelper.Audience));

        using var response = await CallProtected(first);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, string.Join(", ", response.Headers.WwwAuthenticate));
        Assert.AreEqual(userId, response.Headers.GetValues("X-Test-Identity-Id").Single());
    }

    [TestMethod]
    public async Task RejectsInvalidAndLegacyTokens()
    {
        var good = ApiTokenHelper.CreateToken(Admin, AdminRoles);
        var parts = good.Split('.');
        var payload = Base64UrlEncoder.Decode(parts[1]).Replace("test-user-id", "tampered-id");
        var tampered = parts[0] + "." + Base64UrlEncoder.Encode(payload) + "." + parts[2];
        var tokens = new[]
        {
            tampered,
            ApiTokenHelper.CreateToken(Admin, AdminRoles, signingKey: "FAKE-OTHER-TEST-SIGNING-KEY-123456789012345"),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, issuer: "https://wrong.test.invalid"),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, audience: "https://wrong.test.invalid"),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, audience: ApiTokenHelper.Audience + "/"),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, issuer: null),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, audience: null),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, issuer: null, audience: null, subject: null),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, subject: null),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, subject: " "),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, expires: DateTime.UtcNow.AddMinutes(-1)),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, omitExpiration: true),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, notBefore: DateTime.UtcNow.AddMinutes(10)),
            ApiTokenHelper.CreateToken(Admin, AdminRoles, algorithm: SecurityAlgorithms.HmacSha384)
        };

        foreach (var token in tokens)
        {
            using var response = await CallProtected(token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [TestMethod]
    public async Task AuthenticatedNonAdminIsForbidden()
    {
        using var response = await CallProtected(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, string.Join(", ", response.Headers.WwwAuthenticate));
    }

    [TestMethod]
    public void MissingOrWeakConfigurationIsRejected()
    {
        var valid = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:SigningKey"] = ApiTokenHelper.FakeSigningKey,
            ["Authentication:Jwt:Issuer"] = ApiTokenHelper.Issuer,
            ["Authentication:Jwt:Audience"] = ApiTokenHelper.Audience
        };
        Assert.IsNotNull(JwtSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(valid).Build()));
        foreach (var key in valid.Keys.ToArray())
        {
            var invalid = new Dictionary<string, string?>(valid) { [key] = "  " };
            Assert.ThrowsException<InvalidOperationException>(() => JwtSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(invalid).Build()));
        }
        foreach (var key in new[] { "short", new string('a', 64) })
        {
            var invalid = new Dictionary<string, string?>(valid) { ["Authentication:Jwt:SigningKey"] = key };
            Assert.ThrowsException<InvalidOperationException>(() => JwtSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(invalid).Build()));
        }
    }

    [DataTestMethod]
    [DoNotParallelize]
    [DataRow("Authentication__Jwt__SigningKey", "short")]
    [DataRow("Authentication__Jwt__Issuer", " ")]
    [DataRow("Authentication__Jwt__Audience", " ")]
    public void InvalidConfigurationStopsPublicApiStartup(string key, string value)
    {
        var previous = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, value);
            using var application = new WebApplicationFactory<Program>();
            var error = Assert.ThrowsException<InvalidOperationException>(() => application.CreateClient());
            StringAssert.Contains(error.Message, key.Replace("__", ":"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
        }
    }

    private static async Task<string> Login()
    {
        using var client = ProgramTest.NewClient;
        using var content = new StringContent(JsonSerializer.Serialize(new AuthenticateRequest
        {
            Username = Admin,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        }), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("api/authenticate", content);
        response.EnsureSuccessStatusCode();
        var model = JsonSerializer.Deserialize<AuthenticateResponse>(await response.Content.ReadAsStringAsync(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.IsNotNull(model);
        Assert.IsTrue(model.Result);
        return model.Token;
    }

    private static async Task<HttpResponseMessage> CallProtected(string token)
    {
        using var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.DeleteAsync("api/catalog-items/0");
    }
}
