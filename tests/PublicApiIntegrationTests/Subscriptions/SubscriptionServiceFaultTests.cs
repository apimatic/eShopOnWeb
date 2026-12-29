using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

/// <summary>HttpClient stub under the real SDK client, driving the real service through its fault paths.</summary>
public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
    public List<(HttpMethod Method, string Path)> Requests { get; } = new();
    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
    {
        Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
        var response = _responder(request);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    public int Count(HttpMethod m, string pathPart) => Requests.Count(r => r.Method == m && r.Path.Contains(pathPart));
}

[TestClass]
public class SubscriptionServiceFaultTests
{
    private const string Family = "fam";
    private static readonly SubscriberIdentity Who = new("user-1", "jo.doe@example.com", "Jo", "Doe");

    private static string Product(string handle, int cents = 2900) =>
        "{\"id\":1,\"handle\":\"" + handle + "\",\"name\":\"" + handle + "\",\"price_in_cents\":" + cents + ",\"product_family\":{\"handle\":\"" + Family + "\"}}";

    private static string Sub(int id, string state, string plan) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"product\":" + Product(plan) + "}}";

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static MaxioSubscriptionService NewService(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(5), MaxJitter = TimeSpan.Zero },
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan }, options);
        return new MaxioSubscriptionService(client,
            Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = Family }),
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static HttpResponseMessage Plans() =>
        Json(HttpStatusCode.OK, "[{\"product\":" + Product("pro", 29900) + "},{\"product\":" + Product("basic") + "}]");

    [TestMethod]
    public async Task Subscribe_Twice_WritesOnce_AndBothCallersGetSuccess()
    {
        var subs = new List<string>();
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/products.json")) return Plans();
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            if (p.Contains("/customers/7/subscriptions.json")) return Json(HttpStatusCode.OK, "[" + string.Join(",", subs) + "]");
            if (r.Method == HttpMethod.Post && p.EndsWith("/subscriptions.json"))
            {
                subs.Add(Sub(11, "active", "pro"));
                return Json(HttpStatusCode.Created, subs[0]);
            }
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var svc = NewService(handler);

        var a = await svc.SubscribeAsync(Who, "pro");
        var b = await svc.SubscribeAsync(Who, "pro");

        Assert.AreEqual(11, a.Id);
        Assert.AreEqual(11, b.Id);
        Assert.AreEqual("active", b.State);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_UnofferedPlan_IsRefusedBeforeAnyWrite()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.Contains("/products.json") ? Plans() : Json(HttpStatusCode.NotFound, "{}"));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => svcOf(handler).SubscribeAsync(Who, "elsewhere"));
        Assert.AreEqual(422, ex.HttpStatus);
        Assert.AreEqual(0, handler.Requests.Count(x => x.Method != HttpMethod.Get));
        static MaxioSubscriptionService svcOf(StubHandler h) => NewService(h);
    }

    [TestMethod]
    public async Task Subscribe_Write503_IsSentOnce_AndCallerGetsCleanFailure()
    {
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/products.json")) return Plans();
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            if (p.Contains("/customers/7/subscriptions.json")) return Json(HttpStatusCode.OK, "[]");
            return Json(HttpStatusCode.ServiceUnavailable, "{}");
        });
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).SubscribeAsync(Who, "pro"));
        Assert.AreEqual(502, ex.HttpStatus);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_DroppedConnection_IsSentOnce_AndSettledByRead()
    {
        var landed = false;
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/products.json")) return Plans();
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            if (p.Contains("/customers/7/subscriptions.json")) return Json(HttpStatusCode.OK, landed ? "[" + Sub(11, "active", "pro") + "]" : "[]");
            landed = true; // the provider acted, then the socket died
            throw new HttpRequestException("connection reset");
        });
        var sub = await NewService(handler).SubscribeAsync(Who, "pro");
        Assert.AreEqual(11, sub.Id);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_DroppedConnection_NothingLanded_IsCleanFailure()
    {
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/products.json")) return Plans();
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            if (p.Contains("/customers/7/subscriptions.json")) return Json(HttpStatusCode.OK, "[]");
            throw new HttpRequestException("connection reset");
        });
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).SubscribeAsync(Who, "pro"));
        Assert.AreEqual(502, ex.HttpStatus);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_LastCallAfterCustomerCreate_500_GivesNoSuccess()
    {
        // new customer; the customer create works, the subscription create answers 500
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/products.json")) return Plans();
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.NotFound, "{}");
            if (r.Method == HttpMethod.Post && p.EndsWith("/customers.json")) return Json(HttpStatusCode.Created, """{"customer":{"id":7}}""");
            if (p.Contains("/customers/7/subscriptions.json")) return Json(HttpStatusCode.OK, "[]");
            return Json(HttpStatusCode.InternalServerError, "{}");
        });
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).SubscribeAsync(Who, "pro"));
        Assert.AreEqual(502, ex.HttpStatus);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Read503ThenOk_Succeeds()
    {
        var calls = 0;
        var handler = new StubHandler(r => ++calls == 1 ? Json(HttpStatusCode.ServiceUnavailable, "{}") : Plans());
        var result = await NewService(handler).ListPlansAsync(default);
        Assert.AreEqual(2, result.Plans.Count);
        Assert.IsTrue(result.IsComplete);
        Assert.AreEqual(2, handler.Requests.Count);
    }

    [TestMethod]
    public async Task Cancel_Write503_SentOnce_And_FailsWhenStillLive()
    {
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            if (p.Contains("/customers/7/subscriptions.json")) return Json(HttpStatusCode.OK, "[" + Sub(11, "active", "pro") + "]");
            return Json(HttpStatusCode.ServiceUnavailable, "{}");
        });
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).CancelAsync(Who, 11));
        Assert.AreEqual(502, ex.HttpStatus);
        Assert.AreEqual(1, handler.Count(HttpMethod.Delete, "/subscriptions/11"));
    }

    [TestMethod]
    public async Task Cancel_DroppedConnection_AfterProviderActed_IsSuccess()
    {
        var canceled = false;
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            if (p.Contains("/customers/7/subscriptions.json")) return Json(HttpStatusCode.OK, "[" + Sub(11, canceled ? "canceled" : "active", "pro") + "]");
            canceled = true;
            throw new HttpRequestException("connection reset");
        });
        var sub = await NewService(handler).CancelAsync(Who, 11);
        Assert.AreEqual("canceled", sub.State);
        Assert.AreEqual(1, handler.Count(HttpMethod.Delete, "/subscriptions/11"));
    }

    [TestMethod]
    public async Task Cancel_AlreadyCanceled_IsSuccessWithoutWrite()
    {
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            return Json(HttpStatusCode.OK, "[" + Sub(11, "canceled", "pro") + "]");
        });
        var sub = await NewService(handler).CancelAsync(Who, 11);
        Assert.AreEqual("canceled", sub.State);
        Assert.AreEqual(0, handler.Requests.Count(x => x.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task Cancel_ForeignSubscription_IsNotFound()
    {
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            return Json(HttpStatusCode.OK, "[" + Sub(11, "active", "pro") + "]");
        });
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).CancelAsync(Who, 999));
        Assert.AreEqual(404, ex.HttpStatus);
        Assert.AreEqual(0, handler.Requests.Count(x => x.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task Switch_Write503_SentOnce_And_FailsWhenStillOnOldPlan()
    {
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/products.json")) return Plans();
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            if (p.Contains("/customers/7/subscriptions.json")) return Json(HttpStatusCode.OK, "[" + Sub(11, "active", "pro") + "]");
            return Json(HttpStatusCode.ServiceUnavailable, "{}");
        });
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).SwitchAsync(Who, 11, "basic"));
        Assert.AreEqual(502, ex.HttpStatus);
        Assert.AreEqual(1, handler.Requests.Count(x => x.Method == HttpMethod.Post && x.Path.Contains("/subscriptions/11/")));
    }

    [TestMethod]
    public async Task Switch_ToCurrentPlan_IsSuccessWithoutWrite()
    {
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/products.json")) return Plans();
            if (p.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            return Json(HttpStatusCode.OK, "[" + Sub(11, "active", "basic") + "]");
        });
        var sub = await NewService(handler).SwitchAsync(Who, 11, "basic");
        Assert.AreEqual("basic", sub.PlanHandle);
        Assert.AreEqual(0, handler.Requests.Count(x => x.Method != HttpMethod.Get));
    }
}
