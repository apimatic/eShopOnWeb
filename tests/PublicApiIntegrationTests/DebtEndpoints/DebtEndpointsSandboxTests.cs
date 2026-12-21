using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Runs the debt endpoints against the real Spinwheel sandbox (no stubs). Needs <c>Spinwheel:ApiKey</c> and, for the
/// linked-user tests, <c>SpinwheelTest:UserId</c> (a sandbox user id) in user-secrets or the environment.
/// </summary>
[TestClass]
public class DebtEndpointsSandboxTests
{
    private static readonly WebApplicationFactory<Program> Factory = new();
    private static HttpClient? _linkedShopper;

    private static string? SandboxUserId =>
        Factory.Services.GetRequiredService<IConfiguration>()["SpinwheelTest:UserId"];

    private static async Task<HttpClient> LinkedShopperAsync()
    {
        var userId = SandboxUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            Assert.Inconclusive("Set SpinwheelTest:UserId to a Spinwheel sandbox user id to run the linked-user tests.");
        }

        if (_linkedShopper is null)
        {
            var client = await DebtTestSupport.NewShopperClientAsync(Factory);
            var response = await client.PutAsync("api/debts/link", DebtTestSupport.JsonBody(new { userId }));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            _linkedShopper = client;
        }
        return _linkedShopper;
    }

    [TestMethod]
    public async Task EndpointsRequireASignedInShopper()
    {
        var client = Factory.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/debts")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/debts/refresh", null)).StatusCode);
    }

    [TestMethod]
    public async Task DebtsBeforeLinkingAnswer409WithReason()
    {
        var client = await DebtTestSupport.NewShopperClientAsync(Factory);
        var response = await client.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        StringAssert.Contains((await DebtTestSupport.ReadJsonAsync(response)).GetProperty("reason").GetString(), "Link your Spinwheel user");
    }

    [TestMethod]
    public async Task LinkingAUserSpinwheelDoesNotKnowAnswers404()
    {
        var client = await DebtTestSupport.NewShopperClientAsync(Factory);
        var response = await client.PutAsync("api/debts/link", DebtTestSupport.JsonBody(new { userId = Guid.NewGuid().ToString() }));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains((await DebtTestSupport.ReadJsonAsync(response)).GetProperty("reason").GetString(), "Spinwheel has no user");
    }

    [TestMethod]
    public async Task LinkIsIdempotentAndExclusive()
    {
        var shopper = await LinkedShopperAsync();
        var again = await shopper.PutAsync("api/debts/link", DebtTestSupport.JsonBody(new { userId = SandboxUserId }));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);

        var other = await DebtTestSupport.NewShopperClientAsync(Factory);
        var taken = await other.PutAsync("api/debts/link", DebtTestSupport.JsonBody(new { userId = SandboxUserId }));
        Assert.AreEqual(HttpStatusCode.Conflict, taken.StatusCode);
    }

    [TestMethod]
    public async Task ListsTheLinkedUsersDebts()
    {
        var shopper = await LinkedShopperAsync();
        var response = await shopper.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var debts = (await DebtTestSupport.ReadJsonAsync(response)).GetProperty("debts");
        foreach (var debt in debts.EnumerateArray())
        {
            Assert.IsFalse(string.IsNullOrEmpty(debt.GetProperty("debtId").GetString()));
            CollectionAssert.Contains(new[] { "creditCard", "studentLoan", "autoLoan", "homeLoan", "personalLoan", "other" }, debt.GetProperty("type").GetString());
        }
    }

    [TestMethod]
    public async Task SavingDetailsOfAnUnknownDebtAnswers404()
    {
        var shopper = await LinkedShopperAsync();
        var response = await shopper.PutAsync($"api/debts/{Guid.NewGuid()}/details", DebtTestSupport.JsonBody(new { accountNumber = "123456789" }));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains((await DebtTestSupport.ReadJsonAsync(response)).GetProperty("reason").GetString(), "does not know a debt");
    }

    [TestMethod]
    public async Task PayableListsEveryDebtSent()
    {
        var shopper = await LinkedShopperAsync();
        var unknown = Guid.NewGuid().ToString();
        var response = await shopper.PostAsync("api/debts/payable", DebtTestSupport.JsonBody(new
        {
            debts = new object[]
            {
                new { debtId = unknown, accountNumber = "123456789" },
                new { debtId = "malformed", cardExpiry = "2029-07" },
            },
        }));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var debts = (await DebtTestSupport.ReadJsonAsync(response)).GetProperty("debts");
        Assert.AreEqual(2, debts.GetArrayLength());
        foreach (var debt in debts.EnumerateArray())
        {
            Assert.IsFalse(debt.GetProperty("saved").GetBoolean());
            Assert.IsFalse(string.IsNullOrEmpty(debt.GetProperty("reason").GetString()));
            Assert.IsFalse(debt.GetProperty("canBePaid").GetBoolean());
        }
    }

    [TestMethod]
    public async Task RefreshWithNothingRefreshableAnswers409()
    {
        var shopper = await LinkedShopperAsync();
        var debts = (await DebtTestSupport.ReadJsonAsync(await shopper.GetAsync("api/debts"))).GetProperty("debts");
        if (debts.GetArrayLength() > 0)
        {
            Assert.Inconclusive("The sandbox test user has debts; this test needs one without refreshable debts.");
        }

        var response = await shopper.PostAsync("api/debts/refresh", null);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        StringAssert.Contains((await DebtTestSupport.ReadJsonAsync(response)).GetProperty("reason").GetString(), "nothing to refresh");
    }

    [TestMethod]
    public async Task UnknownLoanIsReportedAsNotFoundBySpinwheel()
    {
        var userId = SandboxUserId ?? string.Empty;
        if (userId.Length == 0) Assert.Inconclusive("SpinwheelTest:UserId is not set.");

        using var scope = Factory.Services.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<SpinwheelGateway>();
        var ex = await Assert.ThrowsExceptionAsync<SpinwheelCallException>(() =>
            gateway.UpdateLoanAccountNumberAsync(userId, DebtKind.AutoLoan, Guid.NewGuid().ToString(), "1234567"));
        Assert.AreEqual(404, ex.ProviderStatus);
        Assert.AreEqual(404, ex.ClientStatus);
        Assert.IsFalse(string.IsNullOrWhiteSpace(ex.Reason));
    }

    [TestMethod]
    public async Task CreditCardUpdateGoesToTheSecureHostAndFailuresBecome4xx()
    {
        var userId = SandboxUserId ?? string.Empty;
        if (userId.Length == 0) Assert.Inconclusive("SpinwheelTest:UserId is not set.");

        using var scope = Factory.Services.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<SpinwheelGateway>();
        try
        {
            await gateway.UpdateCreditCardAsync(userId, Guid.NewGuid().ToString(), "4111111111111111", null);
            Assert.Fail("Spinwheel accepted an update for a credit card that does not exist.");
        }
        catch (SpinwheelCallException ex)
        {
            // 404 when the key may use the secure host; 403 (answered as 424 with Spinwheel's reason) when it may not.
            Assert.IsTrue(ex.ProviderStatus is 403 or 404, $"Unexpected status {ex.ProviderStatus}: {ex.Reason}");
            Assert.IsTrue(ex.ClientStatus is >= 400 and < 500);
            Assert.IsFalse(string.IsNullOrWhiteSpace(ex.Reason));
        }
    }

    [TestMethod]
    public async Task FindingARefreshThatNeverLandedReturnsNull()
    {
        var userId = SandboxUserId ?? string.Empty;
        if (userId.Length == 0) Assert.Inconclusive("SpinwheelTest:UserId is not set.");

        using var scope = Factory.Services.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<SpinwheelGateway>();
        var found = await gateway.FindRefreshAsync(userId, "eshop-" + Guid.NewGuid().ToString("N"), TimeSpan.FromSeconds(20), default);
        Assert.IsNull(found);
    }
}
