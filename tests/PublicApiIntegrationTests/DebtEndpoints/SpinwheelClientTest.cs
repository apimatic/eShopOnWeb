using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Pure logic tests with a scripted HTTP handler (the real sandbox can't be driven into these states).
/// </summary>
[TestClass]
public class SpinwheelClientTest
{
    private class ScriptedHandler : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Url, string Body)> Calls = new();
        public Func<HttpRequestMessage, string, (HttpStatusCode, string)> Respond = (_, _) => (HttpStatusCode.OK, "{}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Calls) Calls.Add((request.Method, request.RequestUri!.ToString(), body));
            var (status, json) = Respond(request, body);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static SpinwheelClient NewClient(ScriptedHandler handler, SpinwheelSettings? settings = null)
        => new(new HttpClient(handler), new Monitor(settings ?? new SpinwheelSettings { ApiKey = "test-key" }));

    private class Monitor : IOptionsMonitor<SpinwheelSettings>
    {
        public Monitor(SpinwheelSettings s) { CurrentValue = s; }
        public SpinwheelSettings CurrentValue { get; }
        public SpinwheelSettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<SpinwheelSettings, string?> listener) => null;
    }

    private const string UserJson = """
    {"status":{"code":200},"data":{
      "creditCards":[
        {"creditCardId":"cc1","balanceDetails":{"outstandingBalance":1200.5},
         "capabilities":{"payments":{"billPayment":{"availability":"FIELD_ERROR","fieldErrors":[{"field":"CREDIT_CARD_NUMBER","error":"NOT_PRESENT"}]}},
                         "data":{"realtimeBalance":{"availability":"SUPPORTED"}}}},
        {"creditCardId":"cc2","statementSummary":{"statementBalance":30},
         "capabilities":{"payments":{"billPayment":{"availability":"SUPPORTED"}},"data":{"realtimeBalance":{"availability":"NOT_SUPPORTED"}}}}],
      "studentLoans":[{"studentLoanId":"sl1","balanceDetails":{"outstandingBalance":5000},"capabilities":{"payments":{"billPayment":{"availability":"NOT_SUPPORTED"}}}}],
      "homeLoans":[{"homeLoanId":"hl1","balanceDetails":{"outstandingBalance":100000}}],
      "miscellaneousLiabilities":[{"miscellaneousLiabilityId":"m1","balanceDetails":{"outstandingBalance":10}}]
    }}
    """;

    [TestMethod]
    public void ParsesDebts()
    {
        var debts = SpinwheelClient.ParseDebts(JsonNode.Parse(UserJson)!["data"]);
        Assert.AreEqual(5, debts.Count);
        var cc1 = debts.Single(d => d.DebtId == "cc1");
        Assert.AreEqual("creditCard", cc1.Type);
        Assert.AreEqual(1200.5m, cc1.Balance);
        Assert.IsFalse(cc1.CanBePaid);
        CollectionAssert.AreEqual(new[] { "accountNumber" }, cc1.Missing);
        Assert.IsTrue(cc1.SupportsBalanceRefresh);
        var cc2 = debts.Single(d => d.DebtId == "cc2");
        Assert.AreEqual(30m, cc2.Balance);
        Assert.IsTrue(cc2.CanBePaid);
        Assert.AreEqual(0, cc2.Missing.Count);
        Assert.IsFalse(cc2.SupportsBalanceRefresh);
        Assert.AreEqual("studentLoan", debts.Single(d => d.DebtId == "sl1").Type);
        Assert.AreEqual("homeLoan", debts.Single(d => d.DebtId == "hl1").Type);
        Assert.IsFalse(debts.Single(d => d.DebtId == "hl1").CanBePaid);
        Assert.AreEqual("other", debts.Single(d => d.DebtId == "m1").Type);
    }

    [TestMethod]
    public async Task UsesBaseUrlOverridesVerbatimAndSecureHostForCards()
    {
        var handler = new ScriptedHandler();
        handler.Respond = (_, _) => (HttpStatusCode.OK, UserJson);
        var client = NewClient(handler, new SpinwheelSettings { ApiKey = "k", BaseUrl = "https://plain.example/x", SecureBaseUrl = "https://secure.example/y" });
        var debts = await client.GetDebtsAsync("u1", CancellationToken.None);
        await client.UpdateDebtAsync("u1", debts.Single(d => d.DebtId == "cc1"),
            new DebtDetails { AccountNumber = "4111", CardExpiry = "03/2028" }, CancellationToken.None);
        await client.UpdateDebtAsync("u1", debts.Single(d => d.DebtId == "sl1"),
            new DebtDetails { AccountNumber = "4111" }, CancellationToken.None);

        Assert.AreEqual("https://plain.example/x/v1/users?userId=u1", handler.Calls[0].Url);
        Assert.AreEqual("https://secure.example/y/v1/users/u1/creditCards/cc1", handler.Calls[1].Url);
        StringAssert.Contains(handler.Calls[1].Body, "\"month\":\"03\"");
        StringAssert.Contains(handler.Calls[1].Body, "\"year\":\"2028\"");
        Assert.AreEqual("https://plain.example/x/v1/users/u1/studentLoans/sl1", handler.Calls[2].Url);
    }

    [TestMethod]
    public void ValidatesDetails()
    {
        Assert.IsNotNull(DebtDetailsValidator.Validate(new DebtDetails(), DebtKind.CreditCard));
        Assert.IsNull(DebtDetailsValidator.Validate(new DebtDetails { CardExpiry = "03/2028" }, DebtKind.CreditCard));
        Assert.IsNotNull(DebtDetailsValidator.Validate(new DebtDetails { CardExpiry = "13/2028" }, DebtKind.CreditCard));
        Assert.IsNotNull(DebtDetailsValidator.Validate(new DebtDetails { CardExpiry = "03/2028" }, DebtKind.AutoLoan));
        Assert.IsNotNull(DebtDetailsValidator.Validate(new DebtDetails { AccountNumber = "12ab" }, DebtKind.CreditCard));
        var address = new DebtAddress { Line1 = "1 Main", City = "Austin", State = "tx", Zip = "78701" };
        Assert.IsNull(DebtDetailsValidator.Validate(new DebtDetails { BillingAddress = address }, DebtKind.StudentLoan));
        Assert.IsNotNull(DebtDetailsValidator.Validate(new DebtDetails { BillingAddress = address }, DebtKind.CreditCard));
    }

    private static string RefreshStatus(params string[] statuses)
        => new JsonObject { ["data"] = new JsonArray(statuses.Select(s => (JsonNode)new JsonObject { ["refreshTransactionStatus"] = s }).ToArray()) }.ToJsonString();

    [TestMethod]
    public async Task ConcurrentRefreshesShareOneSpinwheelRefreshAndTimeoutIsPickedUp()
    {
        var handler = new ScriptedHandler();
        var inProgress = true;
        handler.Respond = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/liabilities/refresh/")) return (HttpStatusCode.OK, RefreshStatus(inProgress ? "IN_PROGRESS" : "COMPLETED"));
            if (url.EndsWith("/liabilities/refresh")) return (HttpStatusCode.OK, RefreshStatus("IN_PROGRESS"));
            return (HttpStatusCode.OK, UserJson);
        };
        var client = NewClient(handler);
        var coordinator = new RefreshCoordinator(NullLogger<RefreshCoordinator>.Instance, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(20));

        // Two simultaneous requests (original + app retry) and neither is ready in time.
        var results = await Task.WhenAll(
            Task.Run(() => Capture(coordinator.RefreshAsync(client, "u1", CancellationToken.None))),
            Task.Run(() => Capture(coordinator.RefreshAsync(client, "u1", CancellationToken.None))));
        foreach (var r in results)
        {
            Assert.AreEqual(409, ((DebtApiException)r!).StatusCode);
            StringAssert.Contains(r.Message, "still running");
        }
        Assert.AreEqual(1, handler.Calls.Count(c => c.Method == HttpMethod.Post), "only one refresh may be started");

        // The next request picks that refresh up instead of starting another.
        inProgress = false;
        await coordinator.RefreshAsync(client, "u1", CancellationToken.None);
        Assert.AreEqual(1, handler.Calls.Count(c => c.Method == HttpMethod.Post));

        // Once collected, a later request starts a new refresh with a new id.
        await coordinator.RefreshAsync(client, "u1", CancellationToken.None);
        var posts = handler.Calls.Where(c => c.Method == HttpMethod.Post).Select(c => JsonNode.Parse(c.Body)!["extRequestId"]!.GetValue<string>()).ToList();
        Assert.AreEqual(2, posts.Count);
        Assert.AreNotEqual(posts[0], posts[1]);
    }

    [TestMethod]
    public async Task RefreshWithNothingSupportedIs409()
    {
        var handler = new ScriptedHandler();
        handler.Respond = (_, _) => (HttpStatusCode.OK, """{"data":{"studentLoans":[{"studentLoanId":"s"}]}}""");
        var coordinator = new RefreshCoordinator(NullLogger<RefreshCoordinator>.Instance);
        var ex = await Assert.ThrowsExceptionAsync<DebtApiException>(() => coordinator.RefreshAsync(NewClient(handler), "u1", CancellationToken.None));
        Assert.AreEqual(409, ex.StatusCode);
        StringAssert.Contains(ex.Message, "nothing to refresh");
    }

    private static async Task<Exception?> Capture(Task t)
    {
        try { await t; return null; } catch (Exception ex) { return ex; }
    }
}
