using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SpinwheelApi;
using SpinwheelApi.Servers;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Unit tests for <see cref="SpinwheelDebtService"/> that drive the SDK through a stub
/// <see cref="HttpMessageHandler"/> (the SDK's documented test seam). These cover the paths the real
/// sandbox cannot reach with an unverified user: debt projection from a populated profile, the
/// detail-write routing per debt type, and the feature-4 refresh converge/60s-budget logic.
/// They test this app's mapping of real SDK-shaped responses — they do not stub the running app's
/// Spinwheel integration, which talks to the real sandbox (see <see cref="DebtManagerSandboxTests"/>).
/// </summary>
[TestClass]
public class SpinwheelDebtServiceTests
{
    private const string Caller = "shopper@example.com";
    private const string UserId = "11111111-1111-1111-1111-111111111111";

    private const string GetUserJson = """
    {
      "status": {},
      "data": {
        "userId": "11111111-1111-1111-1111-111111111111",
        "updatedOn": 1,
        "createdOn": 1,
        "creditCards": [
          {
            "creditCardId": "cc1", "logoUrl": "x", "cardProfile": {}, "statementSummary": {},
            "balanceDetails": { "outstandingBalance": 1500.5 },
            "capabilities": {
              "payments": { "billPayment": { "availability": "SUPPORTED" } },
              "data": { "realtimeBalance": { "availability": "SUPPORTED" } }
            }
          }
        ],
        "studentLoans": [
          {
            "studentLoanId": "sl1", "logoUrl": "x", "liabilityProfile": {},
            "balanceDetails": { "outstandingBalance": 8000 }, "statementSummary": {},
            "capabilities": {
              "payments": {
                "billPayment": {
                  "availability": "FIELD_ERROR",
                  "fieldErrors": [ { "field": "ACCOUNT_NUMBER", "error": "missing" } ]
                }
              }
            }
          }
        ],
        "autoLoans": [
          {
            "autoLoanId": "al1", "logoUrl": "x", "liabilityProfile": {},
            "balanceDetails": { "outstandingBalance": 20000 }, "statementSummary": {},
            "capabilities": { "payments": { "billPayment": { "availability": "NOT_SUPPORTED" } } }
          }
        ]
      }
    }
    """;

    [TestMethod]
    public async Task Projects_every_debt_with_balance_payability_and_missing()
    {
        var stub = new StubHandler((req, path) =>
            req.Method == HttpMethod.Get && path == "/v1/users"
                ? Ok(GetUserJson)
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = Body("{}") });

        var service = NewService(stub);
        service.LinkUser(Caller, UserId);

        var debts = (await service.GetDebtsAsync(Caller, default)).ToList();

        Assert.AreEqual(3, debts.Count);

        var card = debts.Single(d => d.DebtId == "cc1");
        Assert.AreEqual(DebtType.CreditCard, card.Type);
        Assert.AreEqual(1500.5m, card.Balance);
        Assert.IsTrue(card.CanBePaid);
        Assert.AreEqual(0, card.Missing.Count);

        var loan = debts.Single(d => d.DebtId == "sl1");
        Assert.AreEqual(DebtType.StudentLoan, loan.Type);
        Assert.AreEqual(8000m, loan.Balance);
        Assert.IsFalse(loan.CanBePaid);
        CollectionAssert.AreEqual(new[] { DetailField.AccountNumber }, loan.Missing.ToArray());

        var auto = debts.Single(d => d.DebtId == "al1");
        Assert.AreEqual(DebtType.AutoLoan, auto.Type);
        Assert.IsFalse(auto.CanBePaid);
        Assert.AreEqual(0, auto.Missing.Count);
    }

    [TestMethod]
    public async Task Save_details_for_a_student_loan_goes_to_the_default_host_with_account_and_address()
    {
        var stub = new StubHandler((req, path) =>
        {
            if (req.Method == HttpMethod.Get && path == "/v1/users") return Ok(GetUserJson);
            if (req.Method == HttpMethod.Patch && path.Contains("/studentLoans/sl1")) return Ok(GetUserJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = Body("{}") };
        });

        var service = NewService(stub);
        service.LinkUser(Caller, UserId);

        await service.SaveDetailsAsync(Caller, "sl1", new DebtDetailsInput
        {
            AccountNumber = "123456",
            BillingAddress = new BillingAddressInput { Line1 = "1 Main St", City = "SF", State = "CA", Zip = "94105" },
        }, default);

        var patchIndex = stub.Requests.FindLastIndex(r => r.Method == HttpMethod.Patch);
        Assert.IsTrue(patchIndex >= 0, "a PATCH was issued");
        var patch = stub.Requests[patchIndex];
        Assert.AreEqual("sandbox-api.spinwheel.io", patch.RequestUri!.Host); // Default host, not Secure
        StringAssert.Contains(patch.RequestUri!.AbsolutePath, "/studentLoans/sl1");

        var body = stub.Bodies[patchIndex]!;
        StringAssert.Contains(body, "\"accountNumber\":\"123456\"");
        StringAssert.Contains(body, "\"addressLine1\":\"1 Main St\"");
        StringAssert.Contains(body, "\"state\":\"CA\"");
    }

    [TestMethod]
    public async Task Save_details_for_a_credit_card_goes_to_the_secure_host()
    {
        var stub = new StubHandler((req, path) =>
        {
            if (req.Method == HttpMethod.Get && path == "/v1/users") return Ok(GetUserJson);
            if (req.Method == HttpMethod.Patch && path.Contains("/creditCards/cc1"))
                return Ok("""{ "status": {}, "data": {} }""");
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = Body("{}") };
        });

        var service = NewService(stub);
        service.LinkUser(Caller, UserId);

        try
        {
            await service.SaveDetailsAsync(Caller, "cc1", new DebtDetailsInput { AccountNumber = "123456789" }, default);
        }
        catch (SpinwheelException)
        {
            // the minimal response body may not fully deserialize; the routing is what we assert here
        }

        var patch = stub.Requests.LastOrDefault(r => r.Method == HttpMethod.Patch);
        Assert.IsNotNull(patch);
        Assert.AreEqual("secure-sandbox-api.spinwheel.io", patch!.RequestUri!.Host); // Secure host
        StringAssert.Contains(patch.RequestUri!.AbsolutePath, "/creditCards/cc1");
    }

    [TestMethod]
    public async Task Save_a_card_expiry_on_a_non_card_debt_is_rejected()
    {
        var stub = new StubHandler((req, path) =>
            req.Method == HttpMethod.Get && path == "/v1/users"
                ? Ok(GetUserJson)
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = Body("{}") });

        var service = NewService(stub);
        service.LinkUser(Caller, UserId);

        var ex = await Assert.ThrowsExceptionAsync<SpinwheelException>(() =>
            service.SaveDetailsAsync(Caller, "sl1", new DebtDetailsInput { CardExpiry = "05/2030" }, default));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(stub.Requests.Any(r => r.Method == HttpMethod.Patch), "no write should be attempted");
    }

    [TestMethod]
    public async Task Refresh_starts_once_and_returns_debts_when_the_data_is_ready()
    {
        var stub = new StubHandler((req, path) =>
        {
            if (req.Method == HttpMethod.Post && path.EndsWith("/liabilities/refresh"))
                return Ok(RefreshTxn("IN_PROGRESS"));
            if (req.Method == HttpMethod.Get && path.Contains("/liabilities/refresh/"))
                return Ok(RefreshTxn("COMPLETED"));
            if (req.Method == HttpMethod.Get && path == "/v1/users")
                return Ok(GetUserJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = Body("{}") };
        });

        var service = NewService(stub);
        service.LinkUser(Caller, UserId);

        var debts = await service.RefreshBalancesAsync(Caller, default);

        Assert.IsTrue(debts.Any(d => d.DebtId == "cc1"));
        Assert.AreEqual(1, stub.Requests.Count(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/liabilities/refresh")));
    }

    [TestMethod]
    public async Task Refresh_that_runs_long_is_409_and_the_next_request_picks_up_the_same_refresh()
    {
        var clock = new FakeTimeProvider();
        var inCall2 = false;
        var call2StatusCalls = 0;

        var stub = new StubHandler((req, path) =>
        {
            if (req.Method == HttpMethod.Post && path.EndsWith("/liabilities/refresh"))
                return Ok(RefreshTxn("IN_PROGRESS"));

            if (req.Method == HttpMethod.Get && path.Contains("/liabilities/refresh/"))
            {
                if (!inCall2) return Ok(RefreshTxn("IN_PROGRESS")); // call 1 never finishes → times out
                call2StatusCalls++;
                // call 2: the first status (the adopt check) is still running, then it completes.
                return Ok(RefreshTxn(call2StatusCalls == 1 ? "IN_PROGRESS" : "COMPLETED"));
            }

            if (req.Method == HttpMethod.Get && path == "/v1/users") return Ok(GetUserJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = Body("{}") };
        });

        var service = NewService(stub, clock);
        service.LinkUser(Caller, UserId);

        // Call 1: drive the fake clock past the 60s budget so the poll loop gives up.
        var call1 = service.RefreshBalancesAsync(Caller, default);
        while (!call1.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10);
        }

        var ex = await Assert.ThrowsExceptionAsync<SpinwheelException>(async () => await call1);
        Assert.AreEqual(409, ex.StatusCode);

        // Call 2: picks up the same in-flight refresh (no second start) and returns once it completes.
        inCall2 = true;
        var debts = await service.RefreshBalancesAsync(Caller, default);

        Assert.IsTrue(debts.Any(d => d.DebtId == "cc1"));
        Assert.AreEqual(1, stub.Requests.Count(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/liabilities/refresh")),
            "the refresh must be started exactly once across both requests");
    }

    // ---- helpers ----

    private static SpinwheelDebtService NewService(StubHandler stub, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        var client = new SpinwheelApiClient(new HttpClient(stub), new SpinwheelApiClientOptions
        {
            BearerAuth = "test-token",
            Environment = ServerEnvironment.Sandbox,
            TimeProvider = clock,
        });
        return new SpinwheelDebtService(client, new DebtLinkStore(),
            NullLogger<SpinwheelDebtService>.Instance, clock);
    }

    private static HttpResponseMessage Ok(string json) =>
        new(HttpStatusCode.OK) { Content = Body(json) };

    private static StringContent Body(string json) =>
        new(json, Encoding.UTF8, "application/json");

    private static string RefreshTxn(string status) =>
        $$"""{ "status": {}, "data": [ { "refreshTransactionStatus": "{{status}}", "refreshTransactionId": "t1", "creditCardId": "cc1" } ] }""";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string?> Bodies { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) =>
            _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync(ct).Result);
            var response = _responder(request, request.RequestUri!.AbsolutePath);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
