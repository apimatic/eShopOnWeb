using System;
using System.Collections.Generic;
using System.Linq;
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

namespace PublicApiIntegrationTests;

/// <summary>
/// Failure paths only (a dropped connection, a subscription that is not the caller's): the HttpClient seam
/// stands in for a transport fault, which the real sandbox cannot be made to produce on demand.
/// Success paths are exercised against the real Maxio sandbox.
/// </summary>
[TestClass]
public class BillingFailurePathTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpMethod> Methods { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Methods.Add(request.Method);
            return Task.FromResult(_responder(request));
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static string Sub(string state) =>
        "{\"subscription\":{\"id\":42,\"state\":\"" + state + "\",\"balance_in_cents\":0,\"customer\":{\"reference\":\"demo@example.com\"}}}";

    private static MaxioBillingService Service(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled(),
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        return new MaxioBillingService(client, db, new EfRepository<Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand>(db),
            NullLogger<MaxioBillingService>.Instance);
    }

    [TestMethod]
    public async Task LostConnectionOnPause_IsSettledByReReadingTheSubscription()
    {
        var reads = 0;
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post) throw new HttpRequestException("connection reset");
            return Json(Sub(++reads == 1 ? "active" : "on_hold"));
        });

        var result = await Service(handler).PauseAsync("demo@example.com", 42, CancellationToken.None);

        Assert.AreEqual("on_hold", result.State);
        Assert.AreEqual(1, handler.Methods.Count(m => m == HttpMethod.Post), "a write is never resent");
    }

    [TestMethod]
    public async Task LostConnectionOnPause_WhenReReadShowsNoChange_IsNotReportedAsApplied()
    {
        var handler = new StubHandler(req =>
            req.Method == HttpMethod.Post ? throw new HttpRequestException("connection reset") : Json(Sub("active")));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => Service(handler).PauseAsync("demo@example.com", 42, CancellationToken.None));

        Assert.AreEqual(503, ex.StatusCode);
    }

    [TestMethod]
    public async Task LostConnectionOnPause_WhenReReadFailsToo_IsAnUnknownOutcome()
    {
        var reads = 0;
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post || ++reads > 1) throw new HttpRequestException("down");
            return Json(Sub("active"));
        });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => Service(handler).PauseAsync("demo@example.com", 42, CancellationToken.None));

        Assert.AreEqual(504, ex.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionOfAnotherShopper_AnswersNotFound()
    {
        var handler = new StubHandler(_ => Json(Sub("active")));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => Service(handler).GetSubscriptionAsync("someone-else@example.com", 42, CancellationToken.None));

        Assert.AreEqual(404, ex.StatusCode);
    }
}
