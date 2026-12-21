using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Helpers for the debt endpoint tests: a JWT for an arbitrary shopper, and a direct Spinwheel
/// sandbox SMS connect used to obtain a real <c>userId</c> the tests can link. These tests talk to
/// the real sandbox; they skip (inconclusive) when the API key is not available.
/// </summary>
internal static class SpinwheelSandbox
{
    public const string BaseUrl = "https://sandbox-api.spinwheel.io";

    public static string? ApiKey => Environment.GetEnvironmentVariable("SPINWHEEL_API_KEY");

    public static bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>Builds a signed-in shopper token for the given (unique) username.</summary>
    public static string TokenFor(string username)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, username) };
        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims.ToArray()),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key),
                SecurityAlgorithms.HmacSha256Signature)
        };
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    /// <summary>
    /// Connects a fresh sandbox user via SMS and returns the Spinwheel <c>userId</c>. The user is
    /// created (IN_PROGRESS) without completing OTP verification, which is enough for the debt
    /// manager's user-scoped read calls to recognise it.
    /// </summary>
    public static async Task<string> ConnectUserAsync()
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        string lastError = "";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var body = new
            {
                extUserId = "eshop-it-" + Guid.NewGuid().ToString("N"),
                dateOfBirth = "1967-06-08",
                phoneNumber = RandomUsMobile(),
                audit = new { consentType = "WRITTEN", tosVersion = "v1.1", tosLanguage = "en" }
            };
            var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            var response = await http.PostAsync($"{BaseUrl}/v1/users/connect/sms", content);
            var text = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.GetProperty("data").GetProperty("userId").GetString()!;
            }

            // A fresh extUserId and number are used on each retry, so region/limit hiccups clear.
            lastError = $"({(int)response.StatusCode}): {text}";
        }

        throw new InvalidOperationException($"Sandbox connect failed after retries {lastError}");
    }

    // Real US area codes, so the sandbox accepts the region; the rest is randomised so repeated
    // runs use different numbers and stay clear of the per-number connect limit.
    private static readonly int[] AreaCodes =
        { 212, 646, 718, 415, 510, 650, 408, 310, 213, 323, 312, 202, 617, 305, 206, 404, 512, 214, 303, 602 };

    private static string RandomUsMobile()
    {
        var rng = Random.Shared;
        int area = AreaCodes[rng.Next(AreaCodes.Length)];
        int exchange = rng.Next(200, 1000);  // exchange: 200-999
        int line = rng.Next(0, 10000);       // line: 0000-9999
        return $"+1{area}{exchange:000}{line:0000}";
    }
}
