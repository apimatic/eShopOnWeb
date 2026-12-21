using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// End-to-end tests of the debt endpoints against the real Spinwheel sandbox (nothing is stubbed).
/// They need Spinwheel:ApiKey in the PublicApi user-secrets, and SPINWHEEL_TEST_USER_ID set to an
/// existing sandbox Spinwheel user for the tests that link one.
/// </summary>
[TestClass]
public class DebtEndpointsSandboxTests
{
    // One shopper per test run owns the sandbox user, since a Spinwheel user links to only one shopper.
    private static readonly string LinkedShopper = $"debt-owner-{Guid.NewGuid():N}@example.com";

    private static string? SandboxUserId => Environment.GetEnvironmentVariable("SPINWHEEL_TEST_USER_ID");

    private static HttpClient ClientFor(string shopper)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetShopperToken(shopper));
        return client;
    }

    private static string NewShopper() => $"shopper-{Guid.NewGuid():N}@example.com";

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task AssertReason(HttpResponseMessage response, HttpStatusCode expected, string contains)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        var json = JsonDocument.Parse(body).RootElement;
        Assert.AreEqual((int)expected, json.GetProperty("statusCode").GetInt32());
        StringAssert.Contains(json.GetProperty("reason").GetString(), contains);
    }

    private static async Task<HttpClient> LinkedClient()
    {
        if (string.IsNullOrWhiteSpace(SandboxUserId))
        {
            Assert.Inconclusive("Set SPINWHEEL_TEST_USER_ID to an existing Spinwheel sandbox user to run this test.");
        }

        var client = ClientFor(LinkedShopper);
        var response = await client.PutAsync("api/debts/link", Json($$"""{"userId":"{{SandboxUserId}}"}"""));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return client;
    }

    [TestMethod]
    public async Task RequiresASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task EveryFeatureAsksAnUnlinkedShopperToLinkFirst()
    {
        var client = ClientFor(NewShopper());

        await AssertReason(await client.GetAsync("api/debts"), HttpStatusCode.Conflict, "Link your Spinwheel user");
        await AssertReason(await client.PutAsync("api/debts/abc/details", Json("""{"accountNumber":"123"}""")), HttpStatusCode.Conflict, "Link your Spinwheel user");
        await AssertReason(await client.PostAsync("api/debts/payable", Json("""{"debts":[{"debtId":"abc","accountNumber":"1"}]}""")), HttpStatusCode.Conflict, "Link your Spinwheel user");
        await AssertReason(await client.PostAsync("api/debts/refresh", null), HttpStatusCode.Conflict, "Link your Spinwheel user");
    }

    [TestMethod]
    public async Task LinkRejectsAMissingOrMalformedUserId()
    {
        var client = ClientFor(NewShopper());

        await AssertReason(await client.PutAsync("api/debts/link", Json("{}")), HttpStatusCode.BadRequest, "userId");
        await AssertReason(await client.PutAsync("api/debts/link", Json("""{"userId":"not-a-uuid"}""")), HttpStatusCode.BadRequest, "UUID");
        await AssertReason(await client.PutAsync("api/debts/link", Json("{nope")), HttpStatusCode.BadRequest, "not valid JSON");
    }

    [TestMethod]
    public async Task LinkAnswers404WhenSpinwheelHasNoSuchUser()
    {
        var client = ClientFor(NewShopper());
        var unknown = Guid.NewGuid();

        await AssertReason(await client.PutAsync("api/debts/link", Json($$"""{"userId":"{{unknown}}"}""")), HttpStatusCode.NotFound, "Spinwheel has no user");
    }

    [TestMethod]
    public async Task LinkIsSafeToRetryAndBelongsToOneShopper()
    {
        var client = await LinkedClient();

        // The mobile app retries: the same link again succeeds.
        var again = await client.PutAsync("api/debts/link", Json($$"""{"userId":"{{SandboxUserId!.ToUpperInvariant()}}"}"""));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(SandboxUserId!.ToLowerInvariant(), (await ReadJson(again)).GetProperty("userId").GetString());

        // A different Spinwheel user cannot replace it.
        await AssertReason(await client.PutAsync("api/debts/link", Json($$"""{"userId":"{{Guid.NewGuid()}}"}""")), HttpStatusCode.Conflict, "already linked");

        // Another shopper cannot take the same Spinwheel user.
        var other = ClientFor(NewShopper());
        await AssertReason(await other.PutAsync("api/debts/link", Json($$"""{"userId":"{{SandboxUserId}}"}""")), HttpStatusCode.Conflict, "another shopper");
    }

    [TestMethod]
    public async Task ListsTheLinkedUsersDebtsFromSpinwheel()
    {
        var client = await LinkedClient();

        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var debts = (await ReadJson(response)).GetProperty("debts");
        Assert.AreEqual(JsonValueKind.Array, debts.ValueKind);
        var types = new[] { "creditCard", "studentLoan", "autoLoan", "homeLoan", "personalLoan", "other" };
        foreach (var debt in debts.EnumerateArray())
        {
            Assert.IsFalse(string.IsNullOrEmpty(debt.GetProperty("debtId").GetString()));
            CollectionAssert.Contains(types, debt.GetProperty("type").GetString());
            debt.GetProperty("balance").GetDecimal();
            debt.GetProperty("canBePaid").GetBoolean();
            Assert.AreEqual(JsonValueKind.Array, debt.GetProperty("missing").ValueKind);
        }
    }

    [TestMethod]
    public async Task SavingDetailsForADebtSpinwheelDoesNotKnowAnswers404()
    {
        var client = await LinkedClient();

        await AssertReason(
            await client.PutAsync($"api/debts/{Guid.NewGuid()}/details", Json("""{"accountNumber":"4111111111111111"}""")),
            HttpStatusCode.NotFound, "Spinwheel does not know");
    }

    [TestMethod]
    public async Task MakePayableReportsEachDebtSeparately()
    {
        var client = await LinkedClient();
        var unknown = Guid.NewGuid().ToString();

        var response = await client.PostAsync("api/debts/payable",
            Json($$"""{"debts":[{"debtId":"{{unknown}}","accountNumber":"123456"},{"accountNumber":"1"}]}"""));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var results = (await ReadJson(response)).GetProperty("debts").EnumerateArray().ToList();
        Assert.AreEqual(2, results.Count);
        Assert.AreEqual(unknown, results[0].GetProperty("debtId").GetString());
        Assert.IsFalse(results[0].GetProperty("saved").GetBoolean());
        StringAssert.Contains(results[0].GetProperty("reason").GetString(), "does not know");
        Assert.IsFalse(results[0].GetProperty("canBePaid").GetBoolean());
        StringAssert.Contains(results[1].GetProperty("reason").GetString(), "debtId is required");
    }

    [TestMethod]
    public async Task MakePayableRejectsAnEmptyOrMissingList()
    {
        var client = await LinkedClient();

        await AssertReason(await client.PostAsync("api/debts/payable", Json("""{"debts":[]}""")), HttpStatusCode.BadRequest, "at least one debt");
        await AssertReason(await client.PostAsync("api/debts/payable", Json("{}")), HttpStatusCode.BadRequest, "debts is required");
    }

    [TestMethod]
    public async Task RefreshSaysThereIsNothingToRefreshWhenNoDebtSupportsIt()
    {
        var client = await LinkedClient();
        var debts = (await ReadJson(await client.GetAsync("api/debts"))).GetProperty("debts");
        if (debts.EnumerateArray().Any(d => d.GetProperty("type").GetString() == "creditCard"))
        {
            Assert.Inconclusive("The sandbox user has credit cards, which may support a refresh.");
        }

        await AssertReason(await client.PostAsync("api/debts/refresh", null), HttpStatusCode.Conflict, "nothing to refresh");
    }

    [TestMethod]
    public async Task UsesSpinwheelBaseUrlOverrideVerbatim()
    {
        // Nothing listens on the discard port: proves the override replaces the sandbox host.
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("Spinwheel:BaseUrl", "http://127.0.0.1:9"));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetShopperToken(NewShopper()));

        var response = await client.PutAsync("api/debts/link", Json($$"""{"userId":"{{Guid.NewGuid()}}"}"""));

        await AssertReason(response, HttpStatusCode.FailedDependency, "could not be reached");
    }
}
