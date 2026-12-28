using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private static readonly SubscriberIdentity Who = new("shopper@example.com", "shopper@example.com");
    private static string Ref => "\"" + MaxioReference() + "\"";
    private static string MaxioReference()
    {
        var m = typeof(MaxioSubscriptionService).GetMethod("ReferenceFor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        return (string)m.Invoke(null, new object[] { Who })!;
    }

    private sealed class Stub : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            return Task.FromResult(Responder(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static MaxioSubscriptionService Build(Stub stub)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            Retry = RetryOptions.Disabled(),
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);
        return new MaxioSubscriptionService(client, new Converge(),
            Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" }),
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static string Cust() => "{\"customer\":{\"id\":7,\"reference\":" + Ref + "}}";

    private const string Plans = """[{"product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900}},{"product":{"id":2,"handle":"basic","name":"Basic","price_in_cents":2900}}]""";

    private static string Sub(int id, string handle, string state, string owner) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"product\":{\"id\":1,\"handle\":\"" + handle
        + "\",\"name\":\"" + handle + "\"},\"customer\":{\"id\":7,\"reference\":" + owner + "}}}";

    [TestMethod]
    public async Task Subscribe_returns_the_held_subscription_without_writing()
    {
        var stub = new Stub();
        stub.Responder = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => Json(Plans),
            "/customers/lookup.json" => Json(Cust()),
            "/subscriptions.json" => Json("[" + Sub(55, "pro", "active", Ref) + "]"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };

        var view = await Build(stub).SubscribeAsync(Who, "pro", default);

        Assert.AreEqual(55, view.SubscriptionId);
        Assert.IsFalse(stub.Calls.Any(c => c.StartsWith("POST")), "no write expected");
    }

    [TestMethod]
    public async Task Subscribe_dropped_connection_is_settled_by_finding_what_landed()
    {
        var stub = new Stub();
        var landed = false;
        stub.Responder = r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Json(Plans);
            if (path == "/customers/lookup.json") return Json(Cust());
            if (r.Method == HttpMethod.Post && path == "/subscriptions.json") { landed = true; throw new HttpRequestException("reset"); }
            if (path == "/subscriptions.json") return Json(landed ? "[" + Sub(56, "pro", "active", Ref) + "]" : "[]");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var view = await Build(stub).SubscribeAsync(Who, "pro", default);

        Assert.AreEqual(56, view.SubscriptionId);
        Assert.AreEqual(1, stub.Calls.Count(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Subscribe_rejects_a_plan_the_family_does_not_offer_before_any_write()
    {
        var stub = new Stub { Responder = _ => Json(Plans) };

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => Build(stub).SubscribeAsync(Who, "nope", default));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Switch_and_cancel_answer_404_for_another_shoppers_subscription()
    {
        var stub = new Stub();
        stub.Responder = r => r.RequestUri!.AbsolutePath.StartsWith("/subscriptions/")
            ? Json(Sub(90, "pro", "active", "\"someone-else\""))
            : Json(Plans);
        var svc = Build(stub);

        var sw = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => svc.SwitchAsync(Who, 90, "basic", default));
        var ca = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => svc.CancelAsync(Who, 90, default));

        Assert.AreEqual(404, sw.StatusCode);
        Assert.AreEqual(404, ca.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.StartsWith("POST") || c.StartsWith("PUT") || c.StartsWith("DELETE")));
    }
}
