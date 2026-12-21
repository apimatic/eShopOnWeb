using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Drives the debt endpoints end to end with only the Spinwheel SDK's HTTP transport replaced. Covers what the sandbox
/// key cannot reach live: a connected user with every kind of debt, the secure credit-card host, and a balance refresh
/// that is in progress. The SDK, the gateway, the debt manager and the Identity store all run for real.
/// </summary>
[TestClass]
public class DebtEndpointsTransportTests
{
    private readonly string UserId = Guid.NewGuid().ToString(); // one Spinwheel user per test: a Spinwheel user links to one shopper only
    private const string CardId = "0b7c2a5e-3f3e-4c64-9d0a-2d6f9c1f2a01";
    private const string StudentLoanId = "1c8d3b6f-4a4f-4d75-8e1b-3e7a0d2a3b02";
    private const string AutoLoanId = "2d9e4c70-5b50-4e86-9f2c-4f8b1e3b4c03";
    private const string HomeLoanId = "3eaf5d81-6c61-4f97-a03d-509c2f4c5d04";
    private const string PersonalLoanId = "4fb06e92-7d72-40a8-b14e-61ad305d6e05";
    private const string OtherId = "50c17fa3-8e83-41b9-c25f-72be416e7f06";

    private string Profile(string cardBillPayment = """{"availability":"FIELD_ERROR","fieldErrors":[{"field":"CREDIT_CARD_NUMBER","error":"MISSING"}]}""",
        string cardBalance = "1500.25",
        string studentBillPayment = """{"availability":"SUPPORTED"}""") => """
        {"status":{"code":200,"desc":"success"},"data":{"userId":"__UserId__","createdOn":1700000000000,"updatedOn":1700000000000,
          "creditCards":[{"creditCardId":"__CardId__","logoUrl":"","cardProfile":{},"statementSummary":{},
            "balanceDetails":{"outstandingBalance":__cardBalance__},
            "capabilities":{"payments":{"billPayment":__cardBillPayment__},"data":{"realtimeBalance":{"availability":"SUPPORTED"}}}}],
          "studentLoans":[{"studentLoanId":"__StudentLoanId__","logoUrl":"","liabilityProfile":{},"balanceDetails":{"outstandingBalance":20000},"statementSummary":{},
            "capabilities":{"payments":{"billPayment":__studentBillPayment__},"data":{"realtimeBalance":{"availability":"NOT_SUPPORTED"}}}}],
          "autoLoans":[{"autoLoanId":"__AutoLoanId__","logoUrl":"","liabilityProfile":{},"balanceDetails":{"outstandingBalance":8000.5},"statementSummary":{},
            "capabilities":{"payments":{"billPayment":{"availability":"NOT_SUPPORTED","description":"ACCOUNT_NUMBER_VERIFICATION_FAILED"}},"data":{"realtimeBalance":{"availability":"NOT_SUPPORTED"}}}}],
          "homeLoans":[{"homeLoanId":"__HomeLoanId__","logoUrl":"","liabilityProfile":{},"balanceDetails":{},"statementSummary":{}}],
          "personalLoans":[{"personalLoanId":"__PersonalLoanId__","logoUrl":"","liabilityProfile":{},"balanceDetails":{"outstandingBalance":300},"statementSummary":{},
            "capabilities":{"payments":{"billPayment":{"availability":"SUPPORTED"}},"data":{"realtimeBalance":{"availability":"NOT_SUPPORTED"}}}}],
          "miscellaneousLiabilities":[{"miscellaneousLiabilityId":"__OtherId__","logoUrl":"","liabilityProfile":{},"balanceDetails":{"outstandingBalance":42},"statementSummary":{},
            "capabilities":{}}]}}
        """
        .Replace("__UserId__", UserId).Replace("__CardId__", CardId).Replace("__StudentLoanId__", StudentLoanId)
        .Replace("__AutoLoanId__", AutoLoanId).Replace("__HomeLoanId__", HomeLoanId).Replace("__PersonalLoanId__", PersonalLoanId)
        .Replace("__OtherId__", OtherId).Replace("__cardBillPayment__", cardBillPayment).Replace("__cardBalance__", cardBalance)
        .Replace("__studentBillPayment__", studentBillPayment);

    private static string RefreshRows(string status) => $$"""
        {"status":{"code":200,"desc":"success"},"data":[{"refreshTransactionStatus":"{{status}}","refreshTransactionId":"tx-1","creditCardId":"{{CardId}}","capability":"REALTIME_BALANCE"}]}
        """;

    private async Task<(StubbedSpinwheelFactory Factory, HttpClient Client)> LinkedShopperAsync(Func<HttpRequestMessage, string?, HttpResponseMessage>? responder = null)
    {
        var factory = new StubbedSpinwheelFactory();
        factory.Stub.Responder = responder ?? ((request, _) => IsGetUser(request)
            ? SpinwheelTransportStub.Json(HttpStatusCode.OK, Profile())
            : new HttpResponseMessage(HttpStatusCode.NotImplemented));
        var client = await DebtTestSupport.NewShopperClientAsync(factory);
        var link = await client.PutAsync("api/debts/link", DebtTestSupport.JsonBody(new { userId = UserId }));
        Assert.AreEqual(HttpStatusCode.OK, link.StatusCode, await link.Content.ReadAsStringAsync());
        return (factory, client);
    }

    private static bool IsGetUser(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/v1/users";

    [TestMethod]
    public async Task DebtsCoverEveryTypeWithBalanceCanBePaidAndMissing()
    {
        var (factory, client) = await LinkedShopperAsync();
        using var _ = factory;

        var response = await client.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var debts = (await DebtTestSupport.ReadJsonAsync(response)).GetProperty("debts").EnumerateArray()
            .ToDictionary(d => d.GetProperty("debtId").GetString()!);

        Assert.AreEqual(6, debts.Count);
        Assert.AreEqual("creditCard", debts[CardId].GetProperty("type").GetString());
        Assert.AreEqual(1500.25m, debts[CardId].GetProperty("balance").GetDecimal());
        Assert.IsFalse(debts[CardId].GetProperty("canBePaid").GetBoolean());
        CollectionAssert.AreEqual(new[] { "accountNumber" }, debts[CardId].GetProperty("missing").EnumerateArray().Select(m => m.GetString()).ToArray());

        Assert.AreEqual("studentLoan", debts[StudentLoanId].GetProperty("type").GetString());
        Assert.IsTrue(debts[StudentLoanId].GetProperty("canBePaid").GetBoolean());
        Assert.AreEqual(0, debts[StudentLoanId].GetProperty("missing").GetArrayLength());

        Assert.AreEqual("autoLoan", debts[AutoLoanId].GetProperty("type").GetString());
        CollectionAssert.AreEqual(new[] { "accountNumber" }, debts[AutoLoanId].GetProperty("missing").EnumerateArray().Select(m => m.GetString()).ToArray());

        Assert.AreEqual("homeLoan", debts[HomeLoanId].GetProperty("type").GetString());
        Assert.AreEqual(JsonValueKind.Null, debts[HomeLoanId].GetProperty("balance").ValueKind);
        Assert.IsFalse(debts[HomeLoanId].GetProperty("canBePaid").GetBoolean());

        Assert.AreEqual("personalLoan", debts[PersonalLoanId].GetProperty("type").GetString());
        Assert.AreEqual("other", debts[OtherId].GetProperty("type").GetString());
    }

    [TestMethod]
    public async Task CardDetailsGoToTheSecureHostAsSpinwheelExpectsThem()
    {
        var (factory, client) = await LinkedShopperAsync((request, _) =>
        {
            if (IsGetUser(request)) return SpinwheelTransportStub.Json(HttpStatusCode.OK, Profile());
            if (request.Method == HttpMethod.Patch && request.RequestUri!.AbsolutePath == $"/v1/users/{UserId}/creditCards/{CardId}")
            {
                return SpinwheelTransportStub.Json(HttpStatusCode.OK, """
                    {"status":{"code":200,"desc":"success"},"data":{"creditCardId":"__CardId__","logoUrl":"","userId":"__UserId__","cardProfile":{},"statementSummary":{}}}
                    """.Replace("__CardId__", CardId).Replace("__UserId__", UserId));
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        });
        using var _ = factory;

        var response = await client.PutAsync($"api/debts/{CardId}/details", DebtTestSupport.JsonBody(new { accountNumber = "4111111111111111", cardExpiry = "07/2029" }));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());

        var patch = factory.Stub.Requests.Single(r => r.Method == HttpMethod.Patch);
        Assert.AreEqual("secure-sandbox-api.spinwheel.io", patch.Uri.Host);
        using var body = JsonDocument.Parse(patch.Body!);
        var cardProfile = body.RootElement.GetProperty("cardProfile");
        Assert.AreEqual("4111111111111111", cardProfile.GetProperty("accountNumber").GetString());
        Assert.AreEqual("07", cardProfile.GetProperty("expirationDate").GetProperty("month").GetString());
        Assert.AreEqual("2029", cardProfile.GetProperty("expirationDate").GetProperty("year").GetString());

        var address = await client.PutAsync($"api/debts/{CardId}/details", DebtTestSupport.JsonBody(new
        {
            billingAddress = new { line1 = "1 Main St", city = "Boston", state = "MA", zip = "02110" },
        }));
        Assert.AreEqual(HttpStatusCode.BadRequest, address.StatusCode);
        Assert.AreEqual(1, factory.Stub.Count(HttpMethod.Patch, "/creditCards/"), "A detail the debt type does not take must not reach Spinwheel.");
    }

    [TestMethod]
    public async Task SpinwheelNotKnowingTheDebtAnswers404()
    {
        var (factory, client) = await LinkedShopperAsync((request, _) =>
        {
            if (IsGetUser(request)) return SpinwheelTransportStub.Json(HttpStatusCode.OK, Profile());
            return SpinwheelTransportStub.Json(HttpStatusCode.NotFound, """{"status":{"code":404,"desc":"AUTO_LOAN not found","messages":[]}}""");
        });
        using var _ = factory;

        var response = await client.PutAsync($"api/debts/{AutoLoanId}/details", DebtTestSupport.JsonBody(new { accountNumber = "998877" }));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains((await DebtTestSupport.ReadJsonAsync(response)).GetProperty("reason").GetString(), AutoLoanId);
    }

    [TestMethod]
    public async Task OneRejectedDebtDoesNotStopTheOthers()
    {
        var reads = 0;
        var (factory, client) = await LinkedShopperAsync((request, _) =>
        {
            if (IsGetUser(request))
            {
                // After the saves Spinwheel reports the student loan payable.
                return SpinwheelTransportStub.Json(HttpStatusCode.OK,
                    System.Threading.Interlocked.Increment(ref reads) <= 2
                        ? Profile(studentBillPayment: """{"availability":"FIELD_ERROR","fieldErrors":[{"field":"BILLING_ADDRESS","error":"MISSING"}]}""")
                        : Profile());
            }
            if (request.Method == HttpMethod.Patch && request.RequestUri!.AbsolutePath.Contains("/autoLoans/"))
            {
                return SpinwheelTransportStub.Json(HttpStatusCode.BadRequest,
                    """{"status":{"code":400,"desc":"Bad Request","messages":[{"desc":"accountNumber is invalid","type":"ERROR"}]}}""");
            }
            if (request.Method == HttpMethod.Patch && request.RequestUri!.AbsolutePath.Contains("/studentLoans/"))
            {
                return SpinwheelTransportStub.Json(HttpStatusCode.OK, Profile());
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        });
        using var _ = factory;

        var before = (await DebtTestSupport.ReadJsonAsync(await client.GetAsync("api/debts"))).GetProperty("debts").EnumerateArray()
            .Single(d => d.GetProperty("debtId").GetString() == StudentLoanId);
        CollectionAssert.AreEqual(new[] { "billingAddress" }, before.GetProperty("missing").EnumerateArray().Select(m => m.GetString()).ToArray());

        var response = await client.PostAsync("api/debts/payable", DebtTestSupport.JsonBody(new
        {
            debts = new object[]
            {
                new { debtId = AutoLoanId, accountNumber = "000" },
                new { debtId = StudentLoanId, billingAddress = new { line1 = "1 Main St", city = "Boston", state = "ma", zip = "02110-1234" } },
            },
        }));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var results = (await DebtTestSupport.ReadJsonAsync(response)).GetProperty("debts").EnumerateArray()
            .ToDictionary(d => d.GetProperty("debtId").GetString()!);

        Assert.IsFalse(results[AutoLoanId].GetProperty("saved").GetBoolean());
        StringAssert.Contains(results[AutoLoanId].GetProperty("reason").GetString(), "accountNumber is invalid");
        Assert.IsFalse(results[AutoLoanId].GetProperty("canBePaid").GetBoolean());

        Assert.IsTrue(results[StudentLoanId].GetProperty("saved").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, results[StudentLoanId].GetProperty("reason").ValueKind);
        Assert.IsTrue(results[StudentLoanId].GetProperty("canBePaid").GetBoolean());

        var studentPatch = factory.Stub.Requests.Single(r => r.Method == HttpMethod.Patch && r.Uri.AbsolutePath.Contains("/studentLoans/"));
        using var body = JsonDocument.Parse(studentPatch.Body!);
        var billing = body.RootElement.GetProperty("creditor").GetProperty("billingAddress");
        Assert.AreEqual("MA", billing.GetProperty("state").GetString());
        Assert.AreEqual("02110", billing.GetProperty("zip").GetString());
        Assert.AreEqual("1234", billing.GetProperty("zipExtension").GetString());
    }

    [TestMethod]
    public async Task RefreshStartsOnceWaitsAndAnswersWithFreshBalances()
    {
        var polls = 0;
        var (factory, client) = await LinkedShopperAsync((request, _) =>
        {
            if (IsGetUser(request)) return SpinwheelTransportStub.Json(HttpStatusCode.OK, Profile(cardBalance: polls >= 2 ? "999.99" : "1500.25"));
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/liabilities/refresh"))
                return SpinwheelTransportStub.Json(HttpStatusCode.OK, RefreshRows("IN_PROGRESS"));
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/liabilities/refresh/"))
                return SpinwheelTransportStub.Json(HttpStatusCode.OK, RefreshRows(System.Threading.Interlocked.Increment(ref polls) >= 2 ? "COMPLETED" : "IN_PROGRESS"));
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        });
        using var _ = factory;

        var response = await RunWithClockAsync(factory, client.PostAsync("api/debts/refresh", null));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var card = (await DebtTestSupport.ReadJsonAsync(response)).GetProperty("debts").EnumerateArray()
            .Single(d => d.GetProperty("debtId").GetString() == CardId);
        Assert.AreEqual(999.99m, card.GetProperty("balance").GetDecimal());

        Assert.AreEqual(1, factory.Stub.Count(HttpMethod.Post, "/liabilities/refresh"));
        var post = factory.Stub.Requests.Single(r => r.Method == HttpMethod.Post);
        using var body = JsonDocument.Parse(post.Body!);
        var extRequestId = body.RootElement.GetProperty("extRequestId").GetString()!;
        Assert.AreEqual(CardId, body.RootElement.GetProperty("creditCards")[0].GetProperty("id").GetString());
        Assert.AreEqual("REALTIME_BALANCE", body.RootElement.GetProperty("creditCards")[0].GetProperty("capabilities")[0].GetString());
        Assert.IsTrue(factory.Stub.Requests.Where(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.Contains("/liabilities/refresh/"))
            .All(r => r.Uri.AbsolutePath.EndsWith("/" + extRequestId)));

        // A repeat of the same request moments later is the same success, without a second refresh.
        var repeat = await RunWithClockAsync(factory, client.PostAsync("api/debts/refresh", null));
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(1, factory.Stub.Count(HttpMethod.Post, "/liabilities/refresh"));
    }

    [TestMethod]
    public async Task RefreshStillRunningAfter60SecondsAnswers409AndTheNextRequestPicksItUp()
    {
        var completed = false;
        var (factory, client) = await LinkedShopperAsync((request, _) =>
        {
            if (IsGetUser(request)) return SpinwheelTransportStub.Json(HttpStatusCode.OK, Profile());
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/liabilities/refresh"))
                return SpinwheelTransportStub.Json(HttpStatusCode.OK, RefreshRows("IN_PROGRESS"));
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/liabilities/refresh/"))
                return SpinwheelTransportStub.Json(HttpStatusCode.OK, RefreshRows(completed ? "COMPLETED" : "IN_PROGRESS"));
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        });
        using var _ = factory;

        var first = await RunWithClockAsync(factory, client.PostAsync("api/debts/refresh", null));
        Assert.AreEqual(HttpStatusCode.Conflict, first.StatusCode);
        StringAssert.Contains((await DebtTestSupport.ReadJsonAsync(first)).GetProperty("reason").GetString(), "still running");

        completed = true;
        var second = await RunWithClockAsync(factory, client.PostAsync("api/debts/refresh", null));
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode, await second.Content.ReadAsStringAsync());
        Assert.AreEqual(1, factory.Stub.Count(HttpMethod.Post, "/liabilities/refresh"), "The second request must pick up the running refresh, not start another.");
    }

    [TestMethod]
    public async Task RefreshWhoseAnswerWasLostIsSettledFromSpinwheelsRecord()
    {
        var (factory, client) = await LinkedShopperAsync((request, _) =>
        {
            if (IsGetUser(request)) return SpinwheelTransportStub.Json(HttpStatusCode.OK, Profile());
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/liabilities/refresh"))
                throw new HttpRequestException("connection reset after the request was sent");
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/liabilities/refresh/"))
                return SpinwheelTransportStub.Json(HttpStatusCode.OK, RefreshRows("COMPLETED"));
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        });
        using var _ = factory;

        var response = await RunWithClockAsync(factory, client.PostAsync("api/debts/refresh", null));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, factory.Stub.Count(HttpMethod.Post, "/liabilities/refresh"), "The refresh is sent once; a lost answer is settled by reading its status.");
    }

    [TestMethod]
    public async Task RefreshRepeatsConcurrentAndAfterADroppedCallAllSucceedWithOneRefresh()
    {
        var polls = 0;
        var (factory, client) = await LinkedShopperAsync((request, _) =>
        {
            if (IsGetUser(request)) return SpinwheelTransportStub.Json(HttpStatusCode.OK, Profile());
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/liabilities/refresh"))
                return SpinwheelTransportStub.Json(HttpStatusCode.OK, RefreshRows("IN_PROGRESS"));
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/liabilities/refresh/"))
                return SpinwheelTransportStub.Json(HttpStatusCode.OK, RefreshRows(System.Threading.Interlocked.Increment(ref polls) >= 4 ? "COMPLETED" : "IN_PROGRESS"));
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        });
        using var _ = factory;

        // Two at once (the app resending while the first is still waiting).
        var both = await RunWithClockAsync(factory, Task.WhenAll(client.PostAsync("api/debts/refresh", null), client.PostAsync("api/debts/refresh", null)));
        foreach (var response in both)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        // Once more.
        Assert.AreEqual(HttpStatusCode.OK, (await RunWithClockAsync(factory, client.PostAsync("api/debts/refresh", null))).StatusCode);

        // A call the app gave up on mid-way, then the same request again.
        using (var cut = new System.Threading.CancellationTokenSource())
        {
            var dropped = client.PostAsync("api/debts/refresh", null, cut.Token);
            cut.Cancel();
            try { await dropped; } catch (OperationCanceledException) { }
        }
        Assert.AreEqual(HttpStatusCode.OK, (await RunWithClockAsync(factory, client.PostAsync("api/debts/refresh", null))).StatusCode);

        Assert.AreEqual(1, factory.Stub.Count(HttpMethod.Post, "/liabilities/refresh"), "Every repeat must be answered from the one refresh Spinwheel holds.");
    }

    [TestMethod]
    public async Task SpinwheelUnavailableBecomesA4xxWithReason()
    {
        var (factory, client) = await LinkedShopperAsync();
        using var _ = factory;
        factory.Stub.Responder = (_, _) => throw new HttpRequestException("no route to host");

        var response = await RunWithClockAsync(factory, client.GetAsync("api/debts"));
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, $"Got {(int)response.StatusCode}");
        StringAssert.Contains((await DebtTestSupport.ReadJsonAsync(response)).GetProperty("reason").GetString(), "Spinwheel");
    }

    /// <summary>Lets the fake clock run while a request is in flight (refresh polling, SDK retry backoff).</summary>
    private static async Task<T> RunWithClockAsync<T>(StubbedSpinwheelFactory factory, Task<T> request)
    {
        for (var i = 0; i < 2000 && !request.IsCompleted; i++)
        {
            await Task.Delay(5);
            factory.Clock.Advance(TimeSpan.FromMilliseconds(500));
        }
        return await request;
    }
}
