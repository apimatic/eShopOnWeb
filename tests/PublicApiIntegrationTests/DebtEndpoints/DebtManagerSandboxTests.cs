using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Exercises the debt-manager endpoints against the REAL Spinwheel sandbox (no stubbing).
/// <para>
/// A fresh sandbox user is created via the public SMS-connect endpoint in <see cref="ClassInitialize"/>.
/// That user is connected but not OTP-verified, so Spinwheel holds a profile with no liabilities — which
/// is exactly what is needed to drive the empty-liability paths of every feature end to end:
/// list (empty), refresh (nothing to refresh → 409), save-details (unknown debt → 404) and
/// make-payable (unknown debt → not saved). Populated-liability paths require an OTP-verified user with
/// an ordered debt profile, which cannot be provisioned headlessly (the OTP is delivered by SMS).
/// </para>
/// <para>Skipped (inconclusive) when <c>SPINWHEEL_API_KEY</c> is not set.</para>
/// </summary>
[TestClass]
public class DebtManagerSandboxTests
{
    // The public Spinwheel sandbox address, used only to provision a throwaway test user. Not a secret.
    private const string SandboxBaseUrl = "https://sandbox-api.spinwheel.io";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static string? _spinwheelUserId;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        if (!ProgramTest.HasRealSpinwheelKey)
        {
            return; // tests will mark themselves inconclusive
        }

        _spinwheelUserId = await CreateSandboxUserAsync();
    }

    private static void RequireKey()
    {
        if (!ProgramTest.HasRealSpinwheelKey)
        {
            Assert.Inconclusive("SPINWHEEL_API_KEY is not set; skipping real-sandbox integration tests.");
        }

        Assert.IsNotNull(_spinwheelUserId, "Could not provision a sandbox user.");
    }

    [TestMethod]
    public async Task Link_then_list_returns_the_linked_users_debts()
    {
        RequireKey();
        var client = AuthClient(NewUser());

        var link = await client.PutAsJsonAsync("api/debts/link", new { userId = _spinwheelUserId });
        Assert.AreEqual(HttpStatusCode.OK, link.StatusCode);

        var list = await client.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);

        var body = await list.Content.ReadFromJsonAsync<DebtsBody>(Json);
        Assert.IsNotNull(body);
        Assert.IsNotNull(body!.Debts); // a freshly connected user has an (empty) debt list
    }

    [TestMethod]
    public async Task List_without_a_link_is_a_4xx_with_a_reason()
    {
        RequireKey();
        var client = AuthClient(NewUser());

        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertHasReason(response);
    }

    [TestMethod]
    public async Task Link_with_no_userId_is_a_400_with_a_reason()
    {
        RequireKey();
        var client = AuthClient(NewUser());

        var response = await client.PutAsJsonAsync("api/debts/link", new { userId = "" });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertHasReason(response);
    }

    [TestMethod]
    public async Task Save_details_for_an_unknown_debt_is_404_with_a_reason()
    {
        RequireKey();
        var client = AuthClient(NewUser());
        await LinkAsync(client);

        var unknownDebtId = Guid.NewGuid().ToString();
        var response = await client.PutAsJsonAsync(
            $"api/debts/{unknownDebtId}/details", new { accountNumber = "123456789" });

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        await AssertHasReason(response);
    }

    [TestMethod]
    public async Task Refresh_with_nothing_to_refresh_is_409_with_a_reason()
    {
        RequireKey();
        var client = AuthClient(NewUser());
        await LinkAsync(client);

        var response = await client.PostAsync("api/debts/refresh", content: null);

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        await AssertHasReason(response);
    }

    [TestMethod]
    public async Task Make_payable_reports_each_debt_sent_even_when_unknown()
    {
        RequireKey();
        var client = AuthClient(NewUser());
        await LinkAsync(client);

        var unknownDebtId = Guid.NewGuid().ToString();
        var response = await client.PostAsJsonAsync("api/debts/payable", new
        {
            debts = new[] { new { debtId = unknownDebtId, accountNumber = "123456789" } },
        });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PayableBody>(Json);
        Assert.IsNotNull(body);
        Assert.AreEqual(1, body!.Debts.Count);
        Assert.AreEqual(unknownDebtId, body.Debts[0].DebtId);
        Assert.IsFalse(body.Debts[0].Saved, "an unknown debt cannot be saved");
        Assert.IsFalse(body.Debts[0].CanBePaid);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.Debts[0].Reason));
    }

    [TestMethod]
    public async Task Endpoints_require_authentication()
    {
        RequireKey();
        var client = ProgramTest.NewClient; // no Authorization header

        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---- helpers ----

    private static async Task LinkAsync(HttpClient client)
    {
        var link = await client.PutAsJsonAsync("api/debts/link", new { userId = _spinwheelUserId });
        Assert.AreEqual(HttpStatusCode.OK, link.StatusCode);
    }

    private static async Task AssertHasReason(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<ErrorBody>(Json);
        Assert.IsNotNull(body);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body!.Reason), "a 4xx answer must carry a reason");
    }

    private static HttpClient AuthClient(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>A JWT for a unique shopper, so each test keeps its own (un)linked identity.</summary>
    private static string NewUser()
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        var claims = new List<Claim> { new(ClaimTypes.Name, userName) };
        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims.ToArray()),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature),
        };
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    private static async Task<string?> CreateSandboxUserAsync()
    {
        var apiKey = Environment.GetEnvironmentVariable("SPINWHEEL_API_KEY");
        using var http = new HttpClient { BaseAddress = new Uri(SandboxBaseUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var payload = new
        {
            extUserId = $"eshop-itest-{Guid.NewGuid():N}",
            // A fresh NANP-valid fictional US mobile per run (555-0100..555-0199), so Spinwheel's
            // per-number verification rate limit does not make repeated test runs flaky.
            phoneNumber = RandomTestPhoneNumber(),
            dateOfBirth = "1967-06-08",
            audit = new
            {
                consentTimestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                consentType = "WRITTEN",
                tosVersion = "v1.0",
                tosLanguage = "en",
            },
        };

        var response = await http.PostAsJsonAsync("/v1/users/connect/sms", payload);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").GetProperty("userId").GetString();
    }

    private static string RandomTestPhoneNumber()
    {
        var rng = Random.Shared;
        int[] areaCodes = { 201, 202, 206, 212, 213, 310, 415, 503, 617, 646 };
        var area = areaCodes[rng.Next(areaCodes.Length)];
        var line = 100 + rng.Next(100); // 0100..0199, the reserved fictional range
        return $"+1{area}555{line:0000}";
    }

    // ---- response shapes (local to the test) ----

    private sealed class DebtsBody
    {
        public List<DebtItem> Debts { get; set; } = new();
    }

    private sealed class DebtItem
    {
        public string DebtId { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public decimal Balance { get; set; }
        public bool CanBePaid { get; set; }
        public List<string> Missing { get; set; } = new();
    }

    private sealed class PayableBody
    {
        public List<PayableItem> Debts { get; set; } = new();
    }

    private sealed class PayableItem
    {
        public string DebtId { get; set; } = string.Empty;
        public bool Saved { get; set; }
        public string? Reason { get; set; }
        public bool CanBePaid { get; set; }
    }

    private sealed class ErrorBody
    {
        public string Reason { get; set; } = string.Empty;
    }
}
