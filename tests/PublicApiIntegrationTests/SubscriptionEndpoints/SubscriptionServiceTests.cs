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
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            var r = Responder(request);
            r.RequestMessage = request;
            return Task.FromResult(r);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string PlansJson = """[{"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";
    private const string CustomerJson = """{"customer":{"id":7,"reference":"eshop-a@b.c","email":"a@b.c"}}""";
    private static string Sub(string state, string handle, int id = 11) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"product_price_in_cents\":100,\"product\":{\"handle\":\"" + handle + "\",\"name\":\"" + handle + "\"}}}";

    private static (SubscriptionService Service, Stub Stub) Create()
    {
        var stub = new Stub();
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
        });
        var settings = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" };
        return (new SubscriptionService(client, settings, NullLogger<SubscriptionService>.Instance), stub);
    }

    [TestMethod]
    public async Task Subscribe_AlreadyHoldingPlan_ReturnsHeldWithoutWriting()
    {
        var (svc, stub) = Create();
        stub.Responder = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => Json(HttpStatusCode.OK, PlansJson),
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, CustomerJson),
            var p when p.Contains("customers/7/subscriptions") => Json(HttpStatusCode.OK, "[" + Sub("active", "eshop-pro") + "]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        };

        var result = await svc.SubscribeAsync("a@b.c", "eshop-pro", default);

        Assert.IsFalse(result.Created);
        Assert.AreEqual(11, result.Subscription.Id);
        Assert.IsFalse(stub.Requests.Any(q => q.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_UnofferedPlan_IsRejectedBeforeAnyWrite()
    {
        var (svc, stub) = Create();
        stub.Responder = _ => Json(HttpStatusCode.OK, PlansJson);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => svc.SubscribeAsync("a@b.c", "nope", default));

        Assert.AreEqual(SubscriptionFailure.BadRequest, ex.Failure);
        Assert.IsFalse(stub.Requests.Any(q => q.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_ServerErrorOnWrite_SendsOnceAndSettlesByRead()
    {
        var (svc, stub) = Create();
        var subscriptionListCalls = 0;
        stub.Responder = r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("product_families")) return Json(HttpStatusCode.OK, PlansJson);
            if (p.Contains("customers/lookup")) return Json(HttpStatusCode.OK, CustomerJson);
            if (p.Contains("customers/7/subscriptions"))
                return Json(HttpStatusCode.OK, ++subscriptionListCalls == 1 ? "[]" : "[" + Sub("active", "eshop-pro") + "]");
            if (r.Method == HttpMethod.Post) return Json(HttpStatusCode.ServiceUnavailable, "{}"); // 503 would be retried by default
            return Json(HttpStatusCode.NotFound, "{}");
        };

        var result = await svc.SubscribeAsync("a@b.c", "eshop-pro", default);

        Assert.AreEqual(1, stub.Requests.Count(q => q.Method == HttpMethod.Post), "write must be sent exactly once");
        Assert.AreEqual(11, result.Subscription.Id); // settled by the read, success for the caller
    }

    [TestMethod]
    public async Task Cancel_OfSomeoneElsesSubscription_IsNotFound()
    {
        var (svc, stub) = Create();
        stub.Responder = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, CustomerJson),
            var p when p.Contains("customers/7/subscriptions") => Json(HttpStatusCode.OK, "[" + Sub("active", "eshop-pro") + "]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        };

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => svc.CancelAsync("a@b.c", 999, default));

        Assert.AreEqual(SubscriptionFailure.NotFound, ex.Failure);
        Assert.IsFalse(stub.Requests.Any(q => q.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task Cancel_AlreadyCanceled_ReturnsSuccessWithoutWriting()
    {
        var (svc, stub) = Create();
        stub.Responder = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, CustomerJson),
            var p when p.Contains("customers/7/subscriptions") => Json(HttpStatusCode.OK, "[" + Sub("canceled", "eshop-pro") + "]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        };

        var info = await svc.CancelAsync("a@b.c", 11, default);

        Assert.AreEqual("canceled", info.State);
        Assert.IsFalse(stub.Requests.Any(q => q.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public void Settings_MissingValues_FailValidation()
    {
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { Subdomain = "s", ProductFamilyHandle = "f" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" }.Validate());
        new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }.Validate();
    }
}
