using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Path, string? Body)> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return _responder(request, body);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private const string Plans =
        """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900}},{"product":{"id":2,"handle":"basic-plan","name":"Basic","price_in_cents":2900}}]""";
    private const string Customer = """{"customer":{"id":10,"reference":"u@x.com"}}""";

    private static string Sub(int id, string handle, string state) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"product_price_in_cents\":100,\"product\":{\"handle\":\"" + handle + "\",\"name\":\"" + handle + "\"}}}";

    private static MaxioSubscriptionService Build(Stub stub)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" }
            });
        return new MaxioSubscriptionService(client,
            Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" }),
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    [TestMethod]
    public async Task Subscribe_ReturnsExistingLiveSubscription_WithoutPosting()
    {
        var stub = new Stub((r, _) => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => Json(HttpStatusCode.OK, Plans),
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.EndsWith("/customers/10/subscriptions.json") => Json(HttpStatusCode.OK, $"[{Sub(5, "eshop-pro", "active")}]"),
            var p when p.EndsWith("/subscriptions/5.json") => Json(HttpStatusCode.OK, Sub(5, "eshop-pro", "active")),
            _ => Json(HttpStatusCode.InternalServerError, "{}")
        });

        var result = await Build(stub).SubscribeAsync("u@x.com", "eshop-pro", default);

        Assert.AreEqual(5, result.Id);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_Is422_AndSendsNoWrite()
    {
        var stub = new Stub((r, _) => Json(HttpStatusCode.OK, Plans));

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(stub).SubscribeAsync("u@x.com", "nope", default));

        Assert.AreEqual(422, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Cancel_NotOwned_Is404_AndSendsNoWrite()
    {
        var stub = new Stub((r, _) => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.EndsWith("/customers/10/subscriptions.json") => Json(HttpStatusCode.OK, $"[{Sub(5, "eshop-pro", "active")}]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}")
        });

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(stub).CancelAsync("u@x.com", 999, default));

        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task Cancel_WriteIsSentOnce_EvenWhenProviderAnswers503()
    {
        var stub = new Stub((r, _) =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/customers/lookup")) return Json(HttpStatusCode.OK, Customer);
            if (p.EndsWith("/customers/10/subscriptions.json")) return Json(HttpStatusCode.OK, $"[{Sub(5, "eshop-pro", "active")}]");
            return Json(HttpStatusCode.ServiceUnavailable, "{}"); // the DELETE
        });

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(stub).CancelAsync("u@x.com", 5, default));

        Assert.AreEqual(502, ex.StatusCode);
        Assert.AreEqual(1, stub.Calls.Count(c => c.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task Switch_SendsMigrationWithHandle()
    {
        var stub = new Stub((r, _) => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => Json(HttpStatusCode.OK, Plans),
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.EndsWith("/customers/10/subscriptions.json") => Json(HttpStatusCode.OK, $"[{Sub(5, "eshop-pro", "active")}]"),
            var p when p.EndsWith("/subscriptions/5/migrations.json") => Json(HttpStatusCode.OK, Sub(5, "basic-plan", "active")),
            var p when p.EndsWith("/subscriptions/5.json") => Json(HttpStatusCode.OK, Sub(5, "basic-plan", "active")),
            _ => Json(HttpStatusCode.InternalServerError, "{}")
        });

        var result = await Build(stub).SwitchPlanAsync("u@x.com", 5, "basic-plan", default);

        Assert.AreEqual("basic-plan", result.PlanHandle);
        var post = stub.Calls.Single(c => c.Method == HttpMethod.Post);
        StringAssert.Contains(post.Body, "\"product_handle\":\"basic-plan\"");
    }
}
