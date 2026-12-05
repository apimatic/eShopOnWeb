using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

/// <summary>
/// Fails the connection on the subscription create (the HTTP seam of the SDK) and checks the app settles the outcome
/// by re-reading with the reference it sent, instead of reporting a failure. Not a stand-in for Maxio: the feature
/// itself is exercised against the sandbox.
/// </summary>
[TestClass]
public class MaxioBillingUnknownOutcomeTest
{
    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; init; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(Responder(request));
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static MaxioBilling Build(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(new Handler { Responder = responder }),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
                Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 0 },
            });
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        return new MaxioBilling(client, db, NullLogger<MaxioBilling>.Instance);
    }

    private const string Product = """{"product":{"id":1,"handle":"gold","name":"Gold","price_in_cents":100}}""";
    private const string Customer = """{"customer":{"id":5,"reference":"a@b.c","email":"a@b.c"}}""";
    private const string Site = """{"site":{"currency":"USD","relationship_invoicing_enabled":true}}""";

    private static HttpResponseMessage Common(HttpRequestMessage r)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.EndsWith("/products.json")) return Json("[" + Product + "]");
        if (path.EndsWith("/site.json")) return Json(Site);
        if (path.Contains("/customers/lookup")) return Json(Customer);
        if (path.Contains("/customers/5/subscriptions")) return Json("[]");
        throw new InvalidOperationException("unexpected call " + r.Method + " " + path);
    }

    [TestMethod]
    public async Task ConnectionFailureOnCreate_ThenNothingFound_SettlesAsNotCreated()
    {
        var billing = Build(r =>
        {
            if (r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
                throw new HttpRequestException("connection reset");
            if (r.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json")) return Json("{}", HttpStatusCode.NotFound);
            return Common(r);
        });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => billing.SubscribeAsync("a@b.c", "gold", CancellationToken.None));
        Assert.AreEqual(502, ex.Status);
        StringAssert.Contains(ex.Message, "outcome checked");
    }

    [TestMethod]
    public async Task ConnectionFailureOnCreate_ThenFoundByReference_AnswersWithTheSubscription()
    {
        var billing = Build(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (r.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
                throw new HttpRequestException("connection reset");
            if (path.EndsWith("/subscriptions/lookup.json"))
                return Json("""{"subscription":{"id":9,"state":"active","balance_in_cents":100,"product":{"id":1,"handle":"gold","name":"Gold"},"customer":{"id":5,"reference":"a@b.c"}}}""");
            return Common(r);
        });

        var dto = await billing.SubscribeAsync("a@b.c", "gold", CancellationToken.None);
        Assert.AreEqual(9, dto.Id);
        Assert.IsFalse(dto.Paid);
    }
}
