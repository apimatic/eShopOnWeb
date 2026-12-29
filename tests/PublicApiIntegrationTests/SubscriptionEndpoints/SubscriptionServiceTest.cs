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
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTest
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            return Task.FromResult(Responder(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string Products = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""";
    private static string Sub(string state) =>
        $$$"""{"subscription":{"id":7,"state":"{{{state}}}","customer":{"id":5},"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","product_family":{"handle":"test-family"}},"next_assessment_at":"2027-01-01T00:00:00Z"}}""";

    private static (SubscriptionService Service, Stub Stub) Create()
    {
        var stub = new Stub();
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
                Timeout = TimeSpan.FromSeconds(5),
            });
        var options = Options.Create(new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "test-family" });
        return (new SubscriptionService(client, options, NullLogger<SubscriptionService>.Instance), stub);
    }

    [TestMethod]
    public async Task SubscribeReturnsExistingSubscriptionWithoutWriting()
    {
        var (service, stub) = Create();
        stub.Responder = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => Json(HttpStatusCode.OK, Products),
            "/customers/lookup.json" => Json(HttpStatusCode.OK, """{"customer":{"id":5}}"""),
            "/customers/5/subscriptions.json" => Json(HttpStatusCode.OK, "[" + Sub("active") + "]"),
            "/subscriptions/7.json" => Json(HttpStatusCode.OK, Sub("active")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };

        var result = await service.SubscribeAsync("a@b.com", "eshop-pro", default);

        Assert.AreEqual(7, result.Id);
        Assert.AreEqual("eshop-pro", result.PlanHandle);
        Assert.IsFalse(stub.Requests.Any(r => r.Method != HttpMethod.Get), "no write must be sent");
    }

    [TestMethod]
    public async Task SubscribeRejectsPlanTheFamilyDoesNotOffer()
    {
        var (service, stub) = Create();
        stub.Responder = _ => Json(HttpStatusCode.OK, Products);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => service.SubscribeAsync("a@b.com", "nope", default));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(stub.Requests.Any(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task CancelSendsTheWriteOnceEvenWhenMaxioAnswers503ThenSettlesByRead()
    {
        var (service, stub) = Create();
        var cancelled = false;
        stub.Responder = r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (r.Method == HttpMethod.Post && path.Contains("/cancel") || r.Method == HttpMethod.Delete)
            {
                cancelled = true; // provider acted, but answered 503
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            return path switch
            {
                "/customers/lookup.json" => Json(HttpStatusCode.OK, """{"customer":{"id":5}}"""),
                "/subscriptions/7.json" => Json(HttpStatusCode.OK, Sub(cancelled ? "canceled" : "active")),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        };

        var result = await service.CancelAsync("a@b.com", 7, default);

        Assert.IsFalse(result.IsActive);
        Assert.AreEqual(1, stub.Requests.Count(r => r.Method != HttpMethod.Get), "the write goes out exactly once");
    }

    [TestMethod]
    public async Task SwitchOfSomeoneElsesSubscriptionLooksLikeNotFound()
    {
        var (service, stub) = Create();
        stub.Responder = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => Json(HttpStatusCode.OK, Products),
            "/customers/lookup.json" => Json(HttpStatusCode.OK, """{"customer":{"id":99}}"""),
            "/subscriptions/7.json" => Json(HttpStatusCode.OK, Sub("active")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => service.SwitchAsync("x@y.com", 7, "eshop-pro", default));

        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(stub.Requests.Any(r => r.Method != HttpMethod.Get));
    }
}
