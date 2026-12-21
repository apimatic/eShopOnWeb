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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Exercises the debt endpoints end-to-end against the real Spinwheel sandbox.
/// Requires Spinwheel:ApiKey (loaded from user-secrets); tests are inconclusive
/// without it. A fully debt-populated user needs an SMS OTP that cannot be obtained
/// headlessly, so these tests cover the reachable surface: linking, auth, the
/// GET /v1/users read path (including Spinwheel's 404), and the no-eligible-refresh case.
/// </summary>
[TestClass]
public class DebtEndpointsSandboxTests
{
    private static WebApplicationFactory<Program> _factory = null!;
    private static string? _apiKey;
    private static string _standardHost = SpinwheelSettings.DefaultSandboxBaseUrl;
    private static string? _connectedUserId;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        _factory = new WebApplicationFactory<Program>();
        using var scope = _factory.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<IOptions<SpinwheelSettings>>().Value;
        _apiKey = settings.ApiKey;
        _standardHost = settings.ResolvedBaseUrl;

        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            _connectedUserId = await ConnectSmsUserAsync();
        }
    }

    [ClassCleanup]
    public static void ClassCleanup() => _factory?.Dispose();

    [TestMethod]
    public async Task Link_WithoutUserId_Returns400()
    {
        RequireApiKey();
        var client = NewClient("link-empty@test.com");

        var response = await client.PutAsync("api/debts/link", Json("{}"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListDebts_WithoutLink_Returns400()
    {
        RequireApiKey();
        var client = NewClient($"nolink-{Guid.NewGuid():N}@test.com");

        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListDebts_WithoutAuth_Returns401()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListDebts_LinkedToUnknownUser_Returns404()
    {
        RequireApiKey();
        var client = NewClient($"unknown-{Guid.NewGuid():N}@test.com");
        await LinkAsync(client, Guid.NewGuid().ToString());

        var response = await client.GetAsync("api/debts");

        // Spinwheel returns 404 for an unknown userId; the endpoint surfaces it as 404.
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ListDebts_LinkedToConnectedUser_ReturnsOk()
    {
        RequireConnectedUser();
        var client = NewClient($"connected-{Guid.NewGuid():N}@test.com");
        await LinkAsync(client, _connectedUserId!);

        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.IsTrue(document.RootElement.TryGetProperty("debts", out var debts));
        Assert.AreEqual(JsonValueKind.Array, debts.ValueKind);
    }

    [TestMethod]
    public async Task SaveDetails_UnknownDebt_Returns404()
    {
        RequireConnectedUser();
        var client = NewClient($"save-{Guid.NewGuid():N}@test.com");
        await LinkAsync(client, _connectedUserId!);

        var response = await client.PutAsync(
            $"api/debts/{Guid.NewGuid()}/details",
            Json("{\"accountNumber\":\"123456789\"}"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task Refresh_NoEligibleDebts_Returns409()
    {
        RequireConnectedUser();
        var client = NewClient($"refresh-{Guid.NewGuid():N}@test.com");
        await LinkAsync(client, _connectedUserId!);

        var response = await client.PostAsync("api/debts/refresh", Json("{}"));

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
    }

    // --- helpers ---

    private static void RequireApiKey()
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            Assert.Inconclusive("Spinwheel:ApiKey is not configured; skipping sandbox test.");
        }
    }

    private static void RequireConnectedUser()
    {
        RequireApiKey();
        if (string.IsNullOrWhiteSpace(_connectedUserId))
        {
            Assert.Inconclusive("Could not connect a sandbox user; skipping sandbox test.");
        }
    }

    private static HttpClient NewClient(string username)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(username));
        return client;
    }

    private static async Task LinkAsync(HttpClient client, string spinwheelUserId)
    {
        var response = await client.PutAsync("api/debts/link",
            Json($"{{\"userId\":\"{spinwheelUserId}\"}}"));
        response.EnsureSuccessStatusCode();
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static string CreateToken(string username)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, username) };
        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims.ToArray()),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    private static async Task<string?> ConnectSmsUserAsync()
    {
        try
        {
            using var http = new HttpClient();
            var request = new HttpRequestMessage(HttpMethod.Post, $"{_standardHost}/v1/users/connect/sms");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            var extUserId = "eshop-it-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            request.Content = Json($"{{\"phoneNumber\":\"+14155552671\",\"dateOfBirth\":\"1967-06-08\",\"extUserId\":\"{extUserId}\"}}");

            using var response = await http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            using var document = JsonDocument.Parse(body);
            return document.RootElement.GetProperty("data").GetProperty("userId").GetString();
        }
        catch
        {
            return null;
        }
    }
}
