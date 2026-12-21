using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SpinwheelApi;
using SpinwheelApi.Models;
using SpinwheelApi.Requests.Connect;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// End-to-end tests of the debt-manager endpoints against the live Spinwheel sandbox (no stubs).
///
/// A fully-connected sandbox user with a debt profile cannot be created head-less (SMS connect needs a real
/// OTP, KBA needs the documented KBA identity, and the pre-verified endpoints are gated), so the happy-path
/// tests that need liabilities are gated on the <c>SPINWHEEL_TEST_USER_ID</c> environment variable — set it
/// to a connected user's Spinwheel userId to run them. The rest of the surface (link, empty profile, unknown
/// debt, nothing-to-refresh, auth) is exercised live against a fresh SMS-connected user whose profile is empty.
/// </summary>
[TestClass]
public class DebtEndpointsTests
{
    private static bool HasKey =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SPINWHEEL_API_KEY"));

    private static string? EnvTestUserId =>
        Environment.GetEnvironmentVariable("SPINWHEEL_TEST_USER_ID");

    private static string? _emptyUserId;
    private static readonly object _gate = new();

    private static async Task<string> GetEmptyUserIdAsync()
    {
        if (_emptyUserId != null)
            return _emptyUserId;

        var client = ProgramTest.Services.GetRequiredService<SpinwheelApiClient>();
        var response = await client.Connect.ConnectWithSms(new ConnectWithSmsRequest
        {
            Body = new ConnectSmsRequest
            {
                PhoneNumber = "+12163451234",
                DateOfBirth = "1967-06-08",
                ExtUserId = $"eshop-it-{Guid.NewGuid():N}"
            }
        });

        lock (_gate)
        {
            _emptyUserId ??= response.Data.UserId;
        }
        return _emptyUserId!;
    }

    private static HttpClient AuthedClient(string userName)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(userName));
        return client;
    }

    private static async Task LinkAsync(HttpClient client, string userId)
    {
        var response = await client.PutAsJsonAsync("api/debts/link", new { userId });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "Linking a valid user should succeed.");
    }

    private static string UniqueUser() => $"debt-it-{Guid.NewGuid():N}@example.com";

    // -------------------------------------------------------------- Link

    [TestMethod]
    public async Task Link_WithValidUser_Succeeds()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }

        var userId = await GetEmptyUserIdAsync();
        var client = AuthedClient(UniqueUser());

        var response = await client.PutAsJsonAsync("api/debts/link", new { userId });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task Link_WithUnknownUser_Returns4xx()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }

        var client = AuthedClient(UniqueUser());

        var response = await client.PutAsJsonAsync("api/debts/link",
            new { userId = "00000000-0000-0000-0000-000000000000" });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Link_WithoutAuth_Returns401()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }

        var client = ProgramTest.NewClient; // no token
        var response = await client.PutAsJsonAsync("api/debts/link", new { userId = "x" });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // -------------------------------------------------------------- Debts (feature 1)

    [TestMethod]
    public async Task Debts_WithoutLink_Returns400()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }

        var client = AuthedClient(UniqueUser());
        var response = await client.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Debts_NoAuth_Returns401()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }

        var response = await ProgramTest.NewClient.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Debts_AfterLinkingEmptyUser_ReturnsEmptyList()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }

        var userId = await GetEmptyUserIdAsync();
        var client = AuthedClient(UniqueUser());
        await LinkAsync(client, userId);

        var response = await client.GetAsync("api/debts");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<DebtsResponse>();

        Assert.IsNotNull(body);
        Assert.IsNotNull(body!.Debts);
        Assert.AreEqual(0, body.Debts.Count, "A connected-but-profile-less user has no debts yet.");
    }

    // -------------------------------------------------------------- Save details (feature 2)

    [TestMethod]
    public async Task SaveDetails_UnknownDebt_Returns404()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }

        var userId = await GetEmptyUserIdAsync();
        var client = AuthedClient(UniqueUser());
        await LinkAsync(client, userId);

        var response = await client.PutAsJsonAsync(
            $"api/debts/{Guid.NewGuid()}/details", new { accountNumber = "1234567890" });

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    // -------------------------------------------------------------- Make payable (feature 3)

    [TestMethod]
    public async Task Payable_UnknownDebt_ReportsNotSavedPerDebt()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }

        var userId = await GetEmptyUserIdAsync();
        var client = AuthedClient(UniqueUser());
        await LinkAsync(client, userId);

        var debtId = Guid.NewGuid().ToString();
        var response = await client.PostAsJsonAsync("api/debts/payable", new
        {
            debts = new[] { new { debtId, accountNumber = "1234567890" } }
        });

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<MakeDebtsPayableResponse>();

        Assert.IsNotNull(body);
        Assert.AreEqual(1, body!.Debts.Count);
        Assert.AreEqual(debtId, body.Debts[0].DebtId);
        Assert.IsFalse(body.Debts[0].Saved, "An unknown debt cannot be saved.");
        Assert.IsFalse(body.Debts[0].CanBePaid);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.Debts[0].Reason));
    }

    // -------------------------------------------------------------- Refresh (feature 4)

    [TestMethod]
    public async Task Refresh_NothingToRefresh_Returns409()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }

        var userId = await GetEmptyUserIdAsync();
        var client = AuthedClient(UniqueUser());
        await LinkAsync(client, userId);

        var response = await client.PostAsync("api/debts/refresh", null);

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
    }

    // -------------------------------------------------------------- Happy paths (need a connected user)

    [TestMethod]
    public async Task Debts_ForConnectedUser_ListsDebts()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }
        if (string.IsNullOrWhiteSpace(EnvTestUserId))
        {
            Assert.Inconclusive("Set SPINWHEEL_TEST_USER_ID to a connected sandbox user to run the happy-path tests.");
            return;
        }

        var client = AuthedClient(UniqueUser());
        await LinkAsync(client, EnvTestUserId!);

        var response = await client.GetAsync("api/debts");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<DebtsResponse>();

        Assert.IsNotNull(body);
        Assert.IsTrue(body!.Debts.Count > 0, "A connected user with a debt profile should have debts.");
        foreach (var debt in body.Debts)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(debt.DebtId));
            CollectionAssert.Contains(
                new[] { "creditCard", "studentLoan", "autoLoan", "homeLoan", "personalLoan", "other" },
                debt.Type);
            Assert.IsNotNull(debt.Missing);
        }
    }

    [TestMethod]
    public async Task Refresh_ForConnectedUser_ReturnsDebtsOrConflict()
    {
        if (!HasKey) { Assert.Inconclusive("SPINWHEEL_API_KEY not set."); return; }
        if (string.IsNullOrWhiteSpace(EnvTestUserId))
        {
            Assert.Inconclusive("Set SPINWHEEL_TEST_USER_ID to a connected sandbox user to run the happy-path tests.");
            return;
        }

        var client = AuthedClient(UniqueUser());
        await LinkAsync(client, EnvTestUserId!);

        var response = await client.PostAsync("api/debts/refresh", null);

        // Either the refresh completed within 60 s (200 + debts) or it is still running / nothing to
        // refresh (409). Any other status is a failure.
        Assert.IsTrue(
            response.StatusCode == HttpStatusCode.OK || response.StatusCode == HttpStatusCode.Conflict,
            $"Unexpected status {(int)response.StatusCode}.");

        if (response.StatusCode == HttpStatusCode.OK)
        {
            var body = await response.Content.ReadFromJsonAsync<DebtsResponse>();
            Assert.IsNotNull(body);
            Assert.IsNotNull(body!.Debts);
        }
    }
}
