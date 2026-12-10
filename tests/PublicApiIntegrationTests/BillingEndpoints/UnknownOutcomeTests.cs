using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Fails the connection of a write at the HTTP transport (not Maxio's logic) and checks the write settles by re-reading.</summary>
[TestClass]
public class UnknownOutcomeTests
{
    private const string ActiveSubscription =
        "{\"subscription\":{\"id\":7,\"state\":\"active\",\"balance_in_cents\":0,\"customer\":{\"id\":3,\"reference\":\"shopper@example.com\"}," +
        "\"product\":{\"id\":1,\"handle\":\"p\",\"name\":\"P\"}}}";

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Writes;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get) Interlocked.Increment(ref Writes);
            return Task.FromResult(respond(request));
        }
    }

    private static MaxioBillingService Service(Transport transport)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled()
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.invalid";
        var client = new MaxioAdvancedBillingClient(new HttpClient(transport) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        return new MaxioBillingService(client, db, null!, null!, NullLogger<MaxioBillingService>.Instance);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    [TestMethod]
    public async Task LostPauseAnswerIsSettledByReReadingAndReportsNothingChanged()
    {
        // GET reads work; the pause POST fails at the connection. The re-read shows the subscription is still active.
        var transport = new Transport(req => req.Method == HttpMethod.Get ? Json(ActiveSubscription) : throw new HttpRequestException("connection reset"));
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Service(transport).PauseAsync("shopper@example.com", 7, CancellationToken.None));
        Assert.AreEqual(502, ex.StatusCode);
        Assert.IsFalse(ex.OutcomeUnknown); // settled: the re-read proved nothing changed
        StringAssert.Contains(ex.Message, "nothing was changed");
        Assert.AreEqual(1, transport.Writes); // no resend
    }

    [TestMethod]
    public async Task LostPauseAnswerIsSettledAsSuccessWhenTheReReadShowsTheHold()
    {
        var reads = 0;
        var transport = new Transport(req =>
        {
            if (req.Method != HttpMethod.Get) throw new HttpRequestException("connection reset");
            // first read (ownership check): active; the settle read: the hold landed
            return Json(Interlocked.Increment(ref reads) == 1 ? ActiveSubscription : ActiveSubscription.Replace("\"active\"", "\"on_hold\""));
        });
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Service(transport).PauseAsync("shopper@example.com", 7, CancellationToken.None));
        // the pause landed, so the call completes; it only fails afterwards at the site probe (an unreachable host), never as "not applied"
        Assert.IsFalse(ex.Message.Contains("nothing was changed"));
    }

    [TestMethod]
    public async Task UnreadableReReadLeavesTheOutcomeUnknown()
    {
        var gets = 0;
        var transport = new Transport(req =>
        {
            if (req.Method != HttpMethod.Get) throw new HttpRequestException("connection reset");
            if (Interlocked.Increment(ref gets) == 1) return Json(ActiveSubscription);
            throw new HttpRequestException("still down");
        });
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Service(transport).PauseAsync("shopper@example.com", 7, CancellationToken.None));
        Assert.AreEqual(502, ex.StatusCode);
        Assert.IsTrue(ex.OutcomeUnknown);
    }
}
