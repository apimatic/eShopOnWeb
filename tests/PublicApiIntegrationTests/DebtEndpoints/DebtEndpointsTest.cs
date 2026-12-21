using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Runs against the real Spinwheel sandbox; the API key comes from user-secrets (Spinwheel:ApiKey).
/// The sandbox user below was created (but not connected) in the sandbox, so it holds no debts.
/// </summary>
[TestClass]
public class DebtEndpointsTest
{
    private const string SandboxUserId = "52db46f3-fa70-41e5-9c6d-2ddeb66c9a3c";

    private static HttpClient AuthedClient(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task DebtsBeforeLinkingIs409()
    {
        // admin has never linked a Spinwheel user
        var response = await AuthedClient(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
    }

    [TestMethod]
    public async Task LinkRejectsMalformedUserId()
    {
        var response = await AuthedClient(ApiTokenHelper.GetNormalUserToken())
            .PutAsJsonAsync("api/debts/link", new { userId = "not-a-uuid" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task LinkRejectsUserSpinwheelDoesNotKnow()
    {
        var response = await AuthedClient(ApiTokenHelper.GetNormalUserToken())
            .PutAsJsonAsync("api/debts/link", new { userId = Guid.NewGuid().ToString() });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task LinkedUserFlowAgainstSandbox()
    {
        var client = AuthedClient(ApiTokenHelper.GetNormalUserToken());

        // Linking is idempotent: the app retries, and any answer but a success counts as a failure.
        for (var i = 0; i < 2; i++)
        {
            var link = await client.PutAsJsonAsync("api/debts/link", new { userId = SandboxUserId });
            Assert.AreEqual(HttpStatusCode.OK, link.StatusCode, await link.Content.ReadAsStringAsync());
        }

        var list = await client.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        var body = JsonNode.Parse(await list.Content.ReadAsStringAsync())!;
        Assert.AreEqual(0, body["debts"]!.AsArray().Count);

        var unknown = await client.PutAsJsonAsync($"api/debts/{Guid.NewGuid()}/details", new { accountNumber = "123456789" });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        var payable = await client.PostAsJsonAsync("api/debts/payable",
            new { debts = new[] { new { debtId = Guid.NewGuid().ToString(), accountNumber = "123456789" } } });
        Assert.AreEqual(HttpStatusCode.OK, payable.StatusCode);
        var result = JsonNode.Parse(await payable.Content.ReadAsStringAsync())!["debts"]!.AsArray();
        Assert.AreEqual(1, result.Count);
        Assert.AreEqual(false, result[0]!["saved"]!.GetValue<bool>());
        Assert.AreEqual(false, result[0]!["canBePaid"]!.GetValue<bool>());
        Assert.IsFalse(string.IsNullOrEmpty(result[0]!["reason"]!.GetValue<string>()));

        var empty = await client.PostAsJsonAsync("api/debts/payable", new { debts = Array.Empty<object>() });
        Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode);

        var refresh = await client.PostAsync("api/debts/refresh", null);
        Assert.AreEqual(HttpStatusCode.Conflict, refresh.StatusCode);
        StringAssert.Contains(await refresh.Content.ReadAsStringAsync(), "nothing to refresh");
    }
}
