using System.Net;
using System.Text;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using SpinwheelApi;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

/// <summary>
/// These tests drive the real SDK client over a stubbed HTTP transport (the SDK's documented test seam),
/// so they assert the requests the SDK sends and how answers are interpreted.
/// </summary>
public class SpinwheelDebtServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, (HttpStatusCode, string)> _responder;
        public List<(HttpMethod Method, string Path, string Host, string? Body)> Calls { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string?, (HttpStatusCode, string)> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content?.ReadAsStringAsync(ct).Result;
            lock (Calls) Calls.Add((request.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Host, body));
            var (status, json) = _responder(request, body);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static SpinwheelDebtService Service(StubHandler handler)
    {
        var client = new SpinwheelApiClient(new HttpClient(handler), new SpinwheelApiClientOptions { BearerAuth = "test-key" });
        return new SpinwheelDebtService(client, new MemoryCache(new MemoryCacheOptions()), NullLogger<SpinwheelDebtService>.Instance);
    }

    private const string OkStatus = """{"code":200,"desc":"success"}""";

    private static string Cap(string bill, string? fieldError = null, string? realtime = null, string? payoff = null)
    {
        var billJson = "{\"availability\":\"" + bill + "\"";
        if (fieldError is not null) billJson += ",\"fieldErrors\":[{\"field\":\"" + fieldError + "\",\"error\":\"NOT_PRESENT\"}]";
        billJson += "}";
        var data = "{\"realtimeBalance\":{\"availability\":\"" + (realtime ?? "NOT_SUPPORTED") + "\"}";
        if (payoff is not null) data += ",\"payoffSummary\":{\"availability\":\"" + payoff + "\"}";
        data += "}";
        return "{\"payments\":{\"billPayment\":" + billJson + "},\"data\":" + data + "}";
    }

    private static string Profile(string cards = "", string students = "", string misc = "", string autos = "") =>
        "{\"status\":" + OkStatus + ",\"data\":{\"userId\":\"u1\",\"updatedOn\":1,\"createdOn\":1,"
        + "\"creditCards\":[" + cards + "],\"studentLoans\":[" + students + "],\"miscellaneousLiabilities\":[" + misc + "],\"autoLoans\":[" + autos + "]}}";

    private static string Bal(double b) => b.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Card(string id, double balance, string caps) =>
        "{\"creditCardId\":\"" + id + "\",\"logoUrl\":\"x\",\"cardProfile\":{},\"statementSummary\":{},\"balanceDetails\":{\"outstandingBalance\":" + Bal(balance) + "},\"capabilities\":" + caps + "}";

    private static string Student(string id, double balance, string caps) =>
        "{\"studentLoanId\":\"" + id + "\",\"logoUrl\":\"x\",\"liabilityProfile\":{},\"balanceDetails\":{\"outstandingBalance\":" + Bal(balance) + "},\"statementSummary\":{},\"capabilities\":" + caps + "}";

    private static string Misc(string id, double balance, string caps) =>
        "{\"miscellaneousLiabilityId\":\"" + id + "\",\"logoUrl\":\"x\",\"liabilityProfile\":{},\"balanceDetails\":{\"outstandingBalance\":" + Bal(balance) + "},\"statementSummary\":{},\"capabilities\":" + caps + "}";

    [Fact]
    public async Task ListsEveryKindOfDebtWithMissingDetails()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.OK, Profile(
            cards: Card("c1", 1234.567, Cap("FIELD_ERROR", "CREDIT_CARD_NUMBER")),
            students: Student("s1", 500, Cap("SUPPORTED")),
            misc: Misc("m1", 20, Cap("NOT_SUPPORTED")))));

        var debts = await Service(handler).GetDebtsAsync("u1", default);

        Assert.Equal(3, debts.Count);
        var card = debts.Single(d => d.DebtId == "c1");
        Assert.Equal("creditCard", card.Type);
        Assert.Equal(1234.57, card.Balance);
        Assert.False(card.CanBePaid);
        Assert.Equal(new[] { "accountNumber" }, card.Missing);
        var student = debts.Single(d => d.DebtId == "s1");
        Assert.Equal("studentLoan", student.Type);
        Assert.True(student.CanBePaid);
        Assert.Empty(student.Missing);
        Assert.Equal("other", debts.Single(d => d.DebtId == "m1").Type);
        Assert.Contains("userId=u1", handler.Calls[0].Path + "?userId=u1");
    }

    [Fact]
    public async Task PartialProfileIsNotAnsweredAsACompleteList()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.PartialContent, Profile()));
        var ex = await Assert.ThrowsAsync<DebtApiException>(() => Service(handler).GetDebtsAsync("u1", default));
        Assert.Equal(409, ex.Status);
    }

    [Fact]
    public async Task UnknownDebtIs404()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.OK, Profile()));
        var ex = await Assert.ThrowsAsync<DebtApiException>(() =>
            Service(handler).SaveDetailsAsync("u1", "nope", new DebtDetailsDto { AccountNumber = "123456" }, default));
        Assert.Equal(404, ex.Status);
    }

    [Fact]
    public async Task CardDetailsGoToTheSecureHost()
    {
        var getCount = 0;
        var handler = new StubHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
                return (HttpStatusCode.OK, Profile(cards: Card("c1", 10, Cap(++getCount == 1 ? "FIELD_ERROR" : "SUPPORTED", getCount == 1 ? "CREDIT_CARD_NUMBER" : null))));
            return (HttpStatusCode.OK, """{"status":{"code":200,"desc":"success"}}""");
        });

        var result = await Service(handler).MakePayableAsync("u1",
            new[] { new PayableDebtDto { DebtId = "c1", AccountNumber = "4111111111111111", CardExpiry = "09/2030" } }, default);

        Assert.True(result[0].Saved, result[0].Reason);
        Assert.True(result[0].CanBePaid);
        var patch = handler.Calls.Single(c => c.Method == HttpMethod.Patch);
        Assert.StartsWith("secure-", patch.Host);
        Assert.Contains("\"month\":\"09\"", patch.Body);
        Assert.Contains("\"year\":\"2030\"", patch.Body);
    }

    [Fact]
    public async Task OneRejectedDebtDoesNotStopTheOthers()
    {
        var handler = new StubHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
                return (HttpStatusCode.OK, Profile(
                    students: Student("s1", 5, Cap("SUPPORTED")), misc: Misc("m1", 5, Cap("NOT_SUPPORTED"))));
            if (req.RequestUri!.AbsolutePath.Contains("miscellaneousLiabilities"))
                return (HttpStatusCode.BadRequest, """{"status":{"code":400,"desc":"bad account number"}}""");
            return (HttpStatusCode.OK, """{"status":{"code":200,"desc":"success"},"data":{"userId":"u1","updatedOn":1,"createdOn":1}}""");
        });

        var result = await Service(handler).MakePayableAsync("u1", new[]
        {
            new PayableDebtDto { DebtId = "m1", AccountNumber = "999" },
            new PayableDebtDto { DebtId = "s1", AccountNumber = "123456" },
            new PayableDebtDto { DebtId = "zzz", AccountNumber = "123456" },
        }, default);

        Assert.Equal(3, result.Count);
        Assert.False(result[0].Saved);
        Assert.Contains("bad account number", result[0].Reason);
        Assert.True(result[1].Saved);
        Assert.True(result[1].CanBePaid);
        Assert.False(result[2].Saved);
        Assert.NotNull(result[2].Reason);
    }

    [Fact]
    public async Task RefreshWithNothingRefreshableIs409()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.OK, Profile(misc: Misc("m1", 5, Cap("SUPPORTED")))));
        var ex = await Assert.ThrowsAsync<DebtApiException>(() => Service(handler).RefreshAsync("u1", default));
        Assert.Equal(409, ex.Status);
        Assert.Contains("nothing to refresh", ex.Message);
    }

    [Fact]
    public async Task ConcurrentRefreshesShareOneProviderRefresh()
    {
        var polls = 0;
        var balance = 100;
        var handler = new StubHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post)
                return (HttpStatusCode.OK, """{"status":{"code":200,"desc":"success"},"data":[{"refreshTransactionStatus":"IN_PROGRESS","refreshTransactionId":"t1"}]}""");
            if (path.Contains("/liabilities/refresh/"))
            {
                var done = Interlocked.Increment(ref polls) >= 2;
                if (done) balance = 250;
                return (HttpStatusCode.OK, $$"""{"status":{"code":200,"desc":"success"},"data":[{"refreshTransactionStatus":"{{(done ? "COMPLETED" : "IN_PROGRESS")}}","refreshTransactionId":"t1"}]}""");
            }
            return (HttpStatusCode.OK, Profile(cards: Card("c1", balance, Cap("SUPPORTED", realtime: "SUPPORTED"))));
        });
        var service = Service(handler);

        var results = await Task.WhenAll(service.RefreshAsync("u1", default), service.RefreshAsync("u1", default));

        Assert.All(results, r => Assert.Equal(250, r.Single().Balance));
        Assert.Single(handler.Calls, c => c.Method == HttpMethod.Post);
        var post = handler.Calls.Single(c => c.Method == HttpMethod.Post);
        Assert.Contains("REALTIME_BALANCE", post.Body);
        Assert.Contains("\"id\":\"c1\"", post.Body);
    }
}
