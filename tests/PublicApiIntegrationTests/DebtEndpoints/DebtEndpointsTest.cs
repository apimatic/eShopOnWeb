using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Exercises the debt manager endpoints end-to-end through the API, calling the real Spinwheel
/// sandbox (never a stub). Network-dependent cases are skipped when the sandbox key is absent.
/// </summary>
[TestClass]
public class DebtEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    // One connected sandbox user is enough for every linked-user case; sharing it keeps the test
    // run well under the sandbox's per-number connect limits.
    private static readonly Lazy<Task<string>> SharedUser = new(SpinwheelSandbox.ConnectUserAsync);

    private static HttpClient ClientFor(string? username)
    {
        var client = ProgramTest.NewClient;
        if (username is not null)
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", SpinwheelSandbox.TokenFor(username));
        return client;
    }

    private static string UniqueShopper() => $"shopper-{Guid.NewGuid():N}@example.com";

    [TestMethod]
    public async Task GetDebts_WithoutToken_Unauthorized()
    {
        var client = ClientFor(null);
        var response = await client.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task GetDebts_WhenNotLinked_Conflict()
    {
        var client = ClientFor(UniqueShopper());
        var response = await client.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
    }

    [TestMethod]
    public async Task Link_WithEmptyUserId_BadRequest()
    {
        var client = ClientFor(UniqueShopper());
        var response = await client.PutAsJsonAsync("api/debts/link", new LinkUserRequest { UserId = "" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Link_WithUnknownUserId_BadRequest()
    {
        SkipIfNoKey();
        var client = ClientFor(UniqueShopper());
        var response = await client.PutAsJsonAsync("api/debts/link",
            new LinkUserRequest { UserId = Guid.NewGuid().ToString() });
        // Spinwheel does not recognise the random id -> the endpoint rejects the link with a 4xx.
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task LinkThenListDebts_Succeeds()
    {
        SkipIfNoKey();
        var shopper = UniqueShopper();
        var userId = await SharedUser.Value;
        var client = ClientFor(shopper);

        var link = await client.PutAsJsonAsync("api/debts/link", new LinkUserRequest { UserId = userId });
        Assert.AreEqual(HttpStatusCode.OK, link.StatusCode, await link.Content.ReadAsStringAsync());

        var debtsResponse = await client.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.OK, debtsResponse.StatusCode, await debtsResponse.Content.ReadAsStringAsync());

        var payload = await debtsResponse.Content.ReadFromJsonAsync<DebtsResponse>(Json);
        Assert.IsNotNull(payload);
        Assert.IsNotNull(payload!.Debts);
    }

    [TestMethod]
    public async Task Refresh_WithNothingToRefresh_Conflict()
    {
        SkipIfNoKey();
        var shopper = UniqueShopper();
        var userId = await SharedUser.Value;
        var client = ClientFor(shopper);
        await client.PutAsJsonAsync("api/debts/link", new LinkUserRequest { UserId = userId });

        var response = await client.PostAsync("api/debts/refresh", null);
        // A freshly connected user has no refreshable credit cards.
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task SaveDetails_ForUnknownDebt_NotFound()
    {
        SkipIfNoKey();
        var shopper = UniqueShopper();
        var userId = await SharedUser.Value;
        var client = ClientFor(shopper);
        await client.PutAsJsonAsync("api/debts/link", new LinkUserRequest { UserId = userId });

        var response = await client.PutAsJsonAsync($"api/debts/{Guid.NewGuid()}/details",
            new SaveDebtDetailsRequest { AccountNumber = "4111111111111111" });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Payable_ForUnknownDebt_ReportsNotSavedAndNotPayable()
    {
        SkipIfNoKey();
        var shopper = UniqueShopper();
        var userId = await SharedUser.Value;
        var client = ClientFor(shopper);
        await client.PutAsJsonAsync("api/debts/link", new LinkUserRequest { UserId = userId });

        var debtId = Guid.NewGuid().ToString();
        var request = new MakeDebtsPayableRequest
        {
            Debts = { new PayableDebtInput { DebtId = debtId, AccountNumber = "4111111111111111" } }
        };
        var response = await client.PostAsJsonAsync("api/debts/payable", request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());

        var payload = await response.Content.ReadFromJsonAsync<MakeDebtsPayableResponse>(Json);
        Assert.IsNotNull(payload);
        Assert.AreEqual(1, payload!.Debts.Count);
        Assert.AreEqual(debtId, payload.Debts[0].DebtId);
        Assert.IsFalse(payload.Debts[0].Saved);
        Assert.IsFalse(payload.Debts[0].CanBePaid);
    }

    private static void SkipIfNoKey()
    {
        if (!SpinwheelSandbox.HasApiKey)
            Assert.Inconclusive("SPINWHEEL_API_KEY is not set; skipping the sandbox-dependent test.");
    }
}
