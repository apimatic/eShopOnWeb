using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Billing;

/// <summary>
/// Failure paths only (a lost connection on a write, a refused call): the happy paths are exercised against
/// the Maxio sandbox. The handler below stands in for the network, not for Maxio's behaviour.
/// </summary>
[TestClass]
public class BillingServiceFailureTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string Product = """{"product":{"id":1,"handle":"gold","name":"Gold","price_in_cents":500,"interval":1,"interval_unit":"month"}}""";

    private static (BillingService Service, StubHandler Handler, CatalogContext Db) Build(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled()
        });
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var service = new BillingService(client, db, new EfRepository<CatalogBrand>(db), NullLogger<BillingService>.Instance);
        return (service, handler, db);
    }

    private static HttpResponseMessage Common(HttpRequestMessage r)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.EndsWith("/products.json")) return Json("[" + Product + "]");
        if (path.EndsWith("/site.json")) return Json("""{"site":{"relationship_invoicing_enabled":false,"currency":"USD"}}""");
        if (path.Contains("/customers/lookup")) return Json("""{"customer":{"id":77}}""");
        return Json("{}", HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task Subscribe_ConnectionLostOnCreate_SettlesByReferenceAndSendsTheWriteOnce()
    {
        var (service, handler, db) = Build(r =>
        {
            if (r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
                throw new HttpRequestException("connection reset");
            if (r.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json"))
                return Json("""{"subscription":{"id":555,"state":"active","balance_in_cents":0,"product":{"handle":"gold"}}}""");
            return Common(r);
        });

        var dto = await service.Subscribe("shopper@example.com", "gold", CancellationToken.None);

        Assert.AreEqual(555, dto.Id);
        Assert.IsTrue(dto.Paid);
        Assert.AreEqual(1, handler.Requests.Count(x => x.Method == HttpMethod.Post && x.Path.EndsWith("/subscriptions.json")));
        Assert.AreEqual(555, (await db.MaxioSubscriptionLinks.SingleAsync()).MaxioSubscriptionId);
    }

    [TestMethod]
    public async Task Subscribe_ConnectionLostAndNothingFound_ReleasesTheClaim()
    {
        var (service, _, db) = Build(r =>
        {
            if (r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
                throw new HttpRequestException("connection reset");
            return Common(r);
        });

        await Assert.ThrowsExceptionAsync<MaxioUnknownOutcomeException>(
            () => service.Subscribe("shopper@example.com", "gold", CancellationToken.None));

        Assert.AreEqual(0, await db.MaxioSubscriptionLinks.CountAsync());
    }

    [TestMethod]
    public async Task Subscribe_PlanNotOffered_Is422()
    {
        var (service, handler, _) = Build(Common);

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => service.Subscribe("shopper@example.com", "platinum", CancellationToken.None));

        Assert.AreEqual(422, ex.StatusCode);
        Assert.IsFalse(handler.Requests.Any(x => x.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscription_NotOwnedByCaller_Is404WithoutCallingMaxio()
    {
        var (service, handler, _) = Build(Common);

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => service.GetSubscription("shopper@example.com", 123, CancellationToken.None));

        Assert.AreEqual(404, ex.StatusCode);
        Assert.AreEqual(0, handler.Requests.Count);
    }
}
