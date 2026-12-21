using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Exercises the debt endpoints end to end. Tests marked "sandbox" call the real Spinwheel sandbox: they need
/// Spinwheel:ApiKey (user-secrets of src/PublicApi, loaded from SPINWHEEL_API_KEY) and Spinwheel:TestUserId
/// (a connected sandbox user, or the SPINWHEEL_TEST_USER_ID environment variable); they are inconclusive without them.
/// </summary>
[TestClass]
public class DebtEndpointsTest
{
    private const string LinkedShopper = "debt-shopper@microsoft.com";
    private static readonly string[] DebtTypes = { "creditCard", "studentLoan", "autoLoan", "homeLoan", "personalLoan", "other" };
    private static readonly string[] DetailNames = { "accountNumber", "billingAddress", "cardExpiry" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ------------------------------------------------------------ no Spinwheel needed

    [TestMethod]
    public async Task RequiresSignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AnswersConflictWithReasonWhenNoSpinwheelUserIsLinked()
    {
        var client = ClientFor(NewShopper());
        foreach (var request in new[]
                 {
                     new HttpRequestMessage(HttpMethod.Get, "api/debts"),
                     new HttpRequestMessage(HttpMethod.Post, "api/debts/refresh"),
                     new HttpRequestMessage(HttpMethod.Put, "api/debts/some-debt/details") { Content = JsonContent.Create(new { accountNumber = "123456" }) }
                 })
        {
            var response = await client.SendAsync(request);
            await AssertErrorAsync(response, HttpStatusCode.Conflict, "link");
        }
    }

    [TestMethod]
    public async Task RejectsMalformedSpinwheelUserId()
    {
        var response = await ClientFor(NewShopper()).PutAsJsonAsync("api/debts/link", new { userId = "not-a-uuid" });
        await AssertErrorAsync(response, HttpStatusCode.BadRequest, "userId");
    }

    [TestMethod]
    public async Task RejectsBadAccountDetails()
    {
        var client = ClientFor(NewShopper());

        await AssertErrorAsync(await client.PutAsJsonAsync("api/debts/d1/details", new { cardExpiry = "3/28" }),
            HttpStatusCode.BadRequest, "MM/YYYY");
        await AssertErrorAsync(await client.PutAsJsonAsync("api/debts/d1/details", new { }),
            HttpStatusCode.BadRequest, "at least one");
        await AssertErrorAsync(await client.PutAsync("api/debts/d1/details", new StringContent("{\"accountNumber\":", System.Text.Encoding.UTF8, "application/json")),
            HttpStatusCode.BadRequest, "could not be read");
    }

    [TestMethod]
    public async Task RejectsPayableRequestWithoutDebts()
    {
        var client = ClientFor(NewShopper());
        await AssertErrorAsync(await client.PostAsJsonAsync("api/debts/payable", new { debts = Array.Empty<object>() }),
            HttpStatusCode.BadRequest, "debtId");
        await AssertErrorAsync(await client.PostAsJsonAsync("api/debts/payable", new { debts = new[] { new { debtId = "a" }, new { debtId = "a" } } }),
            HttpStatusCode.BadRequest, "more than once");
    }

    [TestMethod]
    public async Task AnswersFailedDependencyWhenTheApiKeyIsMissing()
    {
        using var factory = ProgramTest.Application.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Spinwheel:ApiKey"] = "" })));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetShopperToken(NewShopper()));

        var response = await client.PutAsJsonAsync("api/debts/link", new { userId = Guid.NewGuid() });

        await AssertErrorAsync(response, (HttpStatusCode)424, "Spinwheel:ApiKey");
    }

    [TestMethod]
    public async Task UsesTheConfiguredBaseUrl()
    {
        // Nothing listens on port 9: the request must go to the configured address and fail there.
        using var factory = ProgramTest.Application.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Spinwheel:ApiKey"] = "placeholder",
                    ["Spinwheel:BaseUrl"] = "http://127.0.0.1:9"
                })));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetShopperToken(NewShopper()));

        var response = await client.PutAsJsonAsync("api/debts/link", new { userId = Guid.NewGuid() });

        await AssertErrorAsync(response, (HttpStatusCode)424, "could not be reached");
    }

    // ------------------------------------------------------------ Spinwheel sandbox

    [TestMethod]
    public async Task Sandbox_LinkingAnUnknownSpinwheelUserAnswersNotFound()
    {
        RequireSandboxKey();
        var response = await ClientFor(NewShopper()).PutAsJsonAsync("api/debts/link", new { userId = Guid.NewGuid() });
        await AssertErrorAsync(response, HttpStatusCode.NotFound, "no user");
    }

    [TestMethod]
    public async Task Sandbox_LinkIsIdempotentAndOnlyOnce()
    {
        var userId = await LinkTestUserAsync();
        var client = ClientFor(LinkedShopper);

        var again = await client.PutAsJsonAsync("api/debts/link", new { userId = userId.ToUpperInvariant() });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());

        await AssertErrorAsync(await client.PutAsJsonAsync("api/debts/link", new { userId = Guid.NewGuid() }),
            HttpStatusCode.Conflict, "once");
        await AssertErrorAsync(await ClientFor(NewShopper()).PutAsJsonAsync("api/debts/link", new { userId }),
            HttpStatusCode.Conflict, "another shopper");
    }

    [TestMethod]
    public async Task Sandbox_ListsDebtsInTheAgreedShape()
    {
        await LinkTestUserAsync();
        var debts = await GetDebtsAsync();

        foreach (var debt in debts)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(debt.GetProperty("debtId").GetString()));
            CollectionAssert.Contains(DebtTypes, debt.GetProperty("type").GetString());
            Assert.IsTrue(debt.TryGetProperty("balance", out _));
            Assert.IsTrue(debt.GetProperty("canBePaid").ValueKind is JsonValueKind.True or JsonValueKind.False);
            foreach (var missing in debt.GetProperty("missing").EnumerateArray())
            {
                CollectionAssert.Contains(DetailNames, missing.GetString());
            }
        }
    }

    [TestMethod]
    public async Task Sandbox_SavingDetailsOfAnUnknownDebtAnswersNotFound()
    {
        await LinkTestUserAsync();
        var response = await ClientFor(LinkedShopper).PutAsJsonAsync($"api/debts/{Guid.NewGuid()}/details", new { accountNumber = "12345678" });
        await AssertErrorAsync(response, HttpStatusCode.NotFound, "does not know");
    }

    [TestMethod]
    public async Task Sandbox_MakePayableListsEveryDebtSent()
    {
        await LinkTestUserAsync();
        var unknown = Guid.NewGuid().ToString();
        var invalid = Guid.NewGuid().ToString();

        var response = await ClientFor(LinkedShopper).PostAsJsonAsync("api/debts/payable", new
        {
            debts = new object[]
            {
                new { debtId = unknown, accountNumber = "12345678" },
                new { debtId = invalid, cardExpiry = "2028-03" }
            }
        });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var results = (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("debts").EnumerateArray().ToList();
        Assert.AreEqual(2, results.Count);
        foreach (var result in results)
        {
            Assert.IsFalse(result.GetProperty("saved").GetBoolean());
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.GetProperty("reason").GetString()));
            Assert.IsFalse(result.GetProperty("canBePaid").GetBoolean());
        }
        Assert.AreEqual(unknown, results[0].GetProperty("debtId").GetString());
        Assert.AreEqual(invalid, results[1].GetProperty("debtId").GetString());
    }

    [TestMethod]
    public async Task Sandbox_RefreshAnswersWithDebtsOrSaysWhy()
    {
        await LinkTestUserAsync();
        var debts = await GetDebtsAsync();

        var response = await ClientFor(LinkedShopper).PostAsync("api/debts/refresh", null);
        var body = await response.Content.ReadAsStringAsync();

        if (debts.Count == 0 || !debts.Any(d => d.GetProperty("type").GetString() == "creditCard"))
        {
            await AssertErrorAsync(response, HttpStatusCode.Conflict, "nothing to refresh");
        }
        else
        {
            Assert.IsTrue(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, body);
        }
    }

    // ------------------------------------------------------------ helpers

    private static string NewShopper() => $"shopper-{Guid.NewGuid():N}@microsoft.com";

    private static HttpClient ClientFor(string shopper)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetShopperToken(shopper));
        return client;
    }

    private static IConfiguration AppConfiguration => ProgramTest.Application.Services.GetRequiredService<IConfiguration>();

    private static void RequireSandboxKey()
    {
        if (string.IsNullOrWhiteSpace(AppConfiguration["Spinwheel:ApiKey"]))
        {
            Assert.Inconclusive("Spinwheel:ApiKey is not configured (dotnet user-secrets, project src/PublicApi).");
        }
    }

    private static async Task<string> LinkTestUserAsync()
    {
        RequireSandboxKey();
        var userId = AppConfiguration["Spinwheel:TestUserId"] ?? Environment.GetEnvironmentVariable("SPINWHEEL_TEST_USER_ID");
        if (string.IsNullOrWhiteSpace(userId))
        {
            Assert.Inconclusive("Set Spinwheel:TestUserId (user-secrets) or SPINWHEEL_TEST_USER_ID to a sandbox Spinwheel user.");
        }

        var response = await ClientFor(LinkedShopper).PutAsJsonAsync("api/debts/link", new { userId });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return userId!;
    }

    private static async Task<List<JsonElement>> GetDebtsAsync()
    {
        var response = await ClientFor(LinkedShopper).GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        return body.GetProperty("debts").EnumerateArray().ToList();
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode expected, string reasonContains)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, text);
        var body = JsonDocument.Parse(text).RootElement;
        var reason = body.GetProperty("reason").GetString();
        Assert.IsNotNull(reason);
        StringAssert.Contains(reason.ToLowerInvariant(), reasonContains.ToLowerInvariant(), text);
    }
}
