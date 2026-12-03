using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.ClassApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioClaimAndGatewayTest
{
    private static CatalogContext NewContext(string db) =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(db).Options);

    [TestMethod]
    public async Task OnlyOneOfManyConcurrentClaimsForTheSameBookingIsAcquired()
    {
        var db = Guid.NewGuid().ToString();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var ctx = NewContext(db);
            var store = new StudioClaimStore(ctx, TimeProvider.System);
            return (await store.ClaimBookingAsync("class:a@b.c:1", "a@b.c", "class", CancellationToken.None)).Outcome;
        }));

        Assert.AreEqual(1, results.Count(r => r == ClaimOutcome.Acquired));
        Assert.AreEqual(7, results.Count(r => r == ClaimOutcome.InProgress));
    }

    [TestMethod]
    public async Task ADoneBookingIsReplayedAndACancelledOneCanBeClaimedAgain()
    {
        var db = Guid.NewGuid().ToString();
        await using var ctx = NewContext(db);
        var store = new StudioClaimStore(ctx, TimeProvider.System);

        var (first, claim) = await store.ClaimBookingAsync("class:a@b.c:2", "a@b.c", "class", CancellationToken.None);
        Assert.AreEqual(ClaimOutcome.Acquired, first);
        await store.CompleteBookingAsync(claim, 42, CancellationToken.None);

        await using var ctx2 = NewContext(db);
        var store2 = new StudioClaimStore(ctx2, TimeProvider.System);
        var (second, done) = await store2.ClaimBookingAsync("class:a@b.c:2", "a@b.c", "class", CancellationToken.None);
        Assert.AreEqual(ClaimOutcome.Replay, second);
        Assert.AreEqual(42, done.MindbodyId);

        var tracked = await store2.FindBookingAsync("a@b.c", "class", 42, CancellationToken.None);
        await store2.MarkCancelledAsync(tracked!);
        var (third, _) = await store2.ClaimBookingAsync("class:a@b.c:2", "a@b.c", "class", CancellationToken.None);
        Assert.AreEqual(ClaimOutcome.Acquired, third);
    }

    private sealed class ConnectionLossHandler : HttpMessageHandler
    {
        public int Posts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.Contains("usertoken/issue", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"AccessToken\":\"t\",\"Expires\":\"2999-01-01T00:00:00Z\"}", Encoding.UTF8, "application/json"),
                });
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref Posts);
                throw new HttpRequestException("connection reset");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    [TestMethod]
    public async Task AWriteThatLosesItsConnectionIsSentOnceAndReportedAsUnknown()
    {
        var handler = new ConnectionLossHandler();
        var client = new MindbodyPublicApiClient(new HttpClient(handler),
            new MindbodyPublicApiClientOptions { ApiKey = "test-key", Timeout = TimeSpan.FromSeconds(5) });
        var settings = Options.Create(new MindbodySettings { ApiKey = "test-key", SiteId = "test-site", Username = "u", Password = "p" });
        var tokens = new StaffTokenProvider(client, settings, TimeProvider.System, NullLogger<StaffTokenProvider>.Instance);
        var gateway = new StudioGateway(client, tokens, settings, NullLogger<StudioGateway>.Instance);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.WriteAsync(
            (token, ct) => client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = "test-site",
                Authorization = token,
                Body = new MindbodyPublicApi.Models.AddClientToClassRequest { ClientId = "1", ClassId = 1 },
            }, cancellationToken: ct), CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(1, handler.Posts); // the SDK never re-sends a POST after a connection failure
    }
}
