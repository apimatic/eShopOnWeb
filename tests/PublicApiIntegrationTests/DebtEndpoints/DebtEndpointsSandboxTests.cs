using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// The debt endpoints end to end, against the Spinwheel sandbox (no stubs).
/// </summary>
[TestClass]
public class DebtEndpointsSandboxTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static HttpClient ClientFor(string shopper)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetShopperToken(shopper));
        return client;
    }

    private static async Task<HttpClient> LinkedClientAsync()
    {
        var userId = await SpinwheelSandbox.UserIdAsync();
        // A Spinwheel user belongs to one shopper; this class links the sandbox user to one shopper once.
        _linkedShopper ??= SpinwheelSandbox.NewShopper();
        var client = ClientFor(_linkedShopper);
        var response = await client.PutAsJsonAsync("api/debts/link", new { userId });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return client;
    }

    private static string? _linkedShopper;

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(), Json);

    private static async Task AssertReasonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await BodyAsync(response);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("reason").GetString()));
    }

    [TestMethod]
    public async Task RequestsWithoutTokenAreUnauthorized()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task DebtsOfUnlinkedShopperAnswer409WithReason()
    {
        SpinwheelSandbox.RequireKey();
        var response = await ClientFor(SpinwheelSandbox.NewShopper()).GetAsync("api/debts");
        await AssertReasonAsync(response, HttpStatusCode.Conflict);
    }

    [TestMethod]
    public async Task LinkRejectsMalformedUserId()
    {
        SpinwheelSandbox.RequireKey();
        var response = await ClientFor(SpinwheelSandbox.NewShopper()).PutAsJsonAsync("api/debts/link", new { userId = "not-a-user" });
        await AssertReasonAsync(response, HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task LinkAnswers404ForUserSpinwheelDoesNotKnow()
    {
        SpinwheelSandbox.RequireKey();
        var response = await ClientFor(SpinwheelSandbox.NewShopper())
            .PutAsJsonAsync("api/debts/link", new { userId = Guid.NewGuid() });
        await AssertReasonAsync(response, HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task LinkIsIdempotentAndConcurrentRepeatsAllSucceed()
    {
        var userId = await SpinwheelSandbox.UserIdAsync();
        var client = await LinkedClientAsync();

        var repeats = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => client.PutAsJsonAsync("api/debts/link", new { userId })));
        foreach (var response in repeats)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.AreEqual(userId, (await BodyAsync(response)).GetProperty("userId").GetString());
        }
    }

    [TestMethod]
    public async Task AnotherShopperCannotLinkTheSameSpinwheelUser()
    {
        var userId = await SpinwheelSandbox.UserIdAsync();
        await LinkedClientAsync();

        var response = await ClientFor(SpinwheelSandbox.NewShopper()).PutAsJsonAsync("api/debts/link", new { userId });
        await AssertReasonAsync(response, HttpStatusCode.Conflict);
    }

    [TestMethod]
    public async Task ListsTheDebtsSpinwheelHolds()
    {
        var client = await LinkedClientAsync();

        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var debts = (await BodyAsync(response)).GetProperty("debts");
        Assert.AreEqual(JsonValueKind.Array, debts.ValueKind);
        foreach (var debt in debts.EnumerateArray())
        {
            Assert.IsTrue(new[] { "creditCard", "studentLoan", "autoLoan", "homeLoan", "personalLoan", "other" }
                .Contains(debt.GetProperty("type").GetString()));
            Assert.AreEqual(JsonValueKind.Array, debt.GetProperty("missing").ValueKind);
        }
    }

    [TestMethod]
    public async Task SavingDetailsOfADebtSpinwheelDoesNotKnowAnswers404()
    {
        var client = await LinkedClientAsync();

        var response = await client.PutAsJsonAsync("api/debts/unknown-debt/details", new { accountNumber = "12345678" });

        await AssertReasonAsync(response, HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task SavingMalformedDetailsAnswers400()
    {
        var client = await LinkedClientAsync();

        await AssertReasonAsync(await client.PutAsJsonAsync("api/debts/any/details", new { cardExpiry = "13/2030" }),
            HttpStatusCode.BadRequest);
        await AssertReasonAsync(await client.PutAsJsonAsync("api/debts/any/details", new { }),
            HttpStatusCode.BadRequest);
        await AssertReasonAsync(await client.PutAsJsonAsync("api/debts/any/details",
            new { billingAddress = new { line1 = "1 Main St", city = "Boston", state = "ZZ", zip = "02110" } }),
            HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task MakePayableListsEveryDebtSentEvenWhenSomeAreRefused()
    {
        var client = await LinkedClientAsync();

        var response = await client.PostAsJsonAsync("api/debts/payable", new
        {
            debts = new object[]
            {
                new { debtId = "unknown-debt", accountNumber = "123456" },
                new { debtId = "other-unknown", cardExpiry = "99/2030" },
                new { debtId = "" },
            },
        });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var debts = (await BodyAsync(response)).GetProperty("debts").EnumerateArray().ToList();
        Assert.AreEqual(3, debts.Count);
        Assert.AreEqual("unknown-debt", debts[0].GetProperty("debtId").GetString());
        Assert.AreEqual("other-unknown", debts[1].GetProperty("debtId").GetString());
        foreach (var debt in debts)
        {
            Assert.IsFalse(debt.GetProperty("saved").GetBoolean());
            Assert.IsFalse(string.IsNullOrWhiteSpace(debt.GetProperty("reason").GetString()));
            Assert.IsFalse(debt.GetProperty("canBePaid").GetBoolean());
        }
    }

    [TestMethod]
    public async Task MakePayableWithNoDebtsAnswers400()
    {
        var client = await LinkedClientAsync();
        await AssertReasonAsync(await client.PostAsJsonAsync("api/debts/payable", new { debts = Array.Empty<object>() }),
            HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task RefreshWithNothingRefreshableAnswers409()
    {
        // The sandbox user has no debts (see SpinwheelSandbox), so none supports a balance refresh.
        var client = await LinkedClientAsync();

        var response = await client.PostAsync("api/debts/refresh", null);

        await AssertReasonAsync(response, HttpStatusCode.Conflict);
        StringAssert.Contains((await BodyAsync(response)).GetProperty("reason").GetString(), "nothing to refresh");
    }
}
