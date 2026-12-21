using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SpinwheelApi;
using SpinwheelApi.Models;
using SpinwheelApi.Requests.Connect;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// The debt manager end to end, against the Spinwheel sandbox (no stubs). Needs a sandbox key in the
/// API's configuration (user-secrets <c>Spinwheel:ApiKey</c>); otherwise these tests are inconclusive.
/// The Spinwheel user comes from <c>SPINWHEEL_TEST_USER_ID</c>, or is created in the sandbox with
/// Connect via SMS using a reserved fictional (555-01xx) number, so no real phone is texted.
/// </summary>
[TestClass]
public class DebtEndpointsTest
{
    private static readonly string[] DebtTypeNames =
        { "creditCard", "studentLoan", "autoLoan", "homeLoan", "personalLoan", "other" };

    private static string? _spinwheelUserId;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        if (!ProgramTest.HasSpinwheelKey)
        {
            return;
        }
        _spinwheelUserId = Environment.GetEnvironmentVariable("SPINWHEEL_TEST_USER_ID");
        if (string.IsNullOrWhiteSpace(_spinwheelUserId))
        {
            var client = ProgramTest.Services.GetRequiredService<SpinwheelApiClient>();
            var connected = await client.Connect.ConnectWithSms(new ConnectWithSmsRequest
            {
                Body = new ConnectSmsRequest
                {
                    PhoneNumber = "+12025550123",
                    DateOfBirth = "1967-06-08",
                    ExtUserId = $"eshop-test-{Guid.NewGuid():N}",
                    Audit = new AuditRequest { ConsentTimestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") },
                },
            });
            _spinwheelUserId = connected.Data.UserId;
        }
    }

    private static void RequireSandbox()
    {
        if (!ProgramTest.HasSpinwheelKey || string.IsNullOrWhiteSpace(_spinwheelUserId))
        {
            Assert.Inconclusive("No Spinwheel sandbox key configured (user-secrets Spinwheel:ApiKey).");
        }
    }

    private static HttpClient ClientFor(string shopper)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(shopper));
        return client;
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static HttpClient? _linked;
    private static readonly object LinkLock = new();

    /// <summary>The one shopper linked to the sandbox user for this test run.</summary>
    private static async Task<HttpClient> LinkedAsync()
    {
        if (_linked is not null)
        {
            return _linked;
        }
        var client = ClientFor("debt-tests-shopper@example.com");
        var response = await client.PutAsync("api/debts/link", Json(new { userId = _spinwheelUserId }));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        lock (LinkLock)
        {
            _linked ??= client;
        }
        return _linked;
    }

    [TestMethod]
    public async Task RequiresSignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task UnlinkedShopperIsToldToLinkFirst()
    {
        var client = ClientFor($"unlinked-{Guid.NewGuid():N}@example.com");
        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "PUT /api/debts/link");
    }

    [TestMethod]
    public async Task LinkWithoutUserIdIsRejected()
    {
        var client = ClientFor($"shopper-{Guid.NewGuid():N}@example.com");
        var response = await client.PutAsync("api/debts/link", Json(new { }));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task LinkToUnknownSpinwheelUserIs404()
    {
        RequireSandbox();
        var client = ClientFor($"shopper-{Guid.NewGuid():N}@example.com");
        var response = await client.PutAsync("api/debts/link", Json(new { userId = Guid.NewGuid().ToString() }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "no user");
    }

    [TestMethod]
    public async Task LinkIsRepeatableAndOwnedByOneShopper()
    {
        RequireSandbox();
        var client = await LinkedAsync();

        // The mobile app resending the same link — several at once — gets the same success.
        var repeats = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            client.PutAsync("api/debts/link", Json(new { userId = _spinwheelUserId }))));
        foreach (var repeat in repeats)
        {
            Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode, await repeat.Content.ReadAsStringAsync());
        }

        var other = ClientFor($"other-{Guid.NewGuid():N}@example.com");
        var taken = await other.PutAsync("api/debts/link", Json(new { userId = _spinwheelUserId }));
        Assert.AreEqual(HttpStatusCode.Conflict, taken.StatusCode);
    }

    [TestMethod]
    public async Task ListsTheLinkedUsersDebts()
    {
        RequireSandbox();
        var client = await LinkedAsync();
        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual("no-store", response.Headers.CacheControl?.ToString());
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListDebtsResponse>();
        Assert.IsNotNull(model?.Debts);
        foreach (var debt in model!.Debts)
        {
            Assert.IsFalse(string.IsNullOrEmpty(debt.DebtId));
            CollectionAssert.Contains(DebtTypeNames, debt.Type);
            Assert.IsNotNull(debt.Missing);
        }
    }

    [TestMethod]
    public async Task DetailsForADebtSpinwheelDoesNotKnowAre404()
    {
        RequireSandbox();
        var client = await LinkedAsync();
        var response = await client.PutAsync($"api/debts/{Guid.NewGuid()}/details", Json(new { accountNumber = "123456789" }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "does not know");
    }

    [TestMethod]
    public async Task EmptyOrMalformedDetailsAre400()
    {
        RequireSandbox();
        var client = await LinkedAsync();

        var empty = await client.PutAsync("api/debts/any/details", Json(new { }));
        Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode);

        var malformed = await client.PutAsync("api/debts/any/details", new StringContent("{not json", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [TestMethod]
    public async Task PayableAnswersEveryDebtSentEvenWhenSomeFail()
    {
        RequireSandbox();
        var client = await LinkedAsync();
        var unknown = Guid.NewGuid().ToString();
        var response = await client.PostAsync("api/debts/payable", Json(new
        {
            debts = new object[]
            {
                new { debtId = unknown, accountNumber = "1234567" },
                new { debtId = "another-unknown", cardExpiry = "07/2030" },
            },
        }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var model = (await response.Content.ReadAsStringAsync()).FromJson<MakeDebtsPayableResponse>();
        Assert.AreEqual(2, model!.Debts.Count);
        Assert.AreEqual(unknown, model.Debts[0].DebtId);
        Assert.IsTrue(model.Debts.All(d => !d.Saved && !string.IsNullOrEmpty(d.Reason) && !d.CanBePaid));
    }

    [TestMethod]
    public async Task PayableWithNoDebtsIs400()
    {
        RequireSandbox();
        var client = await LinkedAsync();
        var response = await client.PostAsync("api/debts/payable", Json(new { debts = Array.Empty<object>() }));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task RefreshAnswersDebtsOrSaysWhyNot()
    {
        RequireSandbox();
        var client = await LinkedAsync();
        var debts = (await (await client.GetAsync("api/debts")).Content.ReadAsStringAsync()).FromJson<ListDebtsResponse>()!.Debts;

        var response = await client.PostAsync("api/debts/refresh", null);
        var body = await response.Content.ReadAsStringAsync();

        if (!debts.Any(d => d.Type == "creditCard"))
        {
            // No credit card can take a balance refresh: 409 and it says there is nothing to refresh.
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, body);
            StringAssert.Contains(body, "nothing to refresh");
        }
        else
        {
            Assert.IsTrue(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, body);
        }
    }
}
