using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public List<string> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var (status, body) = _responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static SubscriptionService Create(Stub stub) => new(
        new MaxioAdvancedBillingClient(new HttpClient(stub),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
                Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled(),
            }),
        Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" }),
        NullLogger<SubscriptionService>.Instance);

    private const string Plans = """[{"product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900}},{"product":{"id":2,"handle":"basic","name":"Basic","price_in_cents":2900}}]""";
    private const string Customer = """{"customer":{"id":7,"reference":"u"}}""";
    private static string Sub(string handle, string state) =>
        "{\"subscription\":{\"id\":9,\"state\":\"" + state + "\",\"product\":{\"handle\":\"" + handle + "\",\"name\":\"" + handle + "\"}}}";
    private static string SubList(string handle, string state) => "[" + Sub(handle, state) + "]";

    private static readonly ShopperIdentity Shopper = new("u", "u@example.com");

    private static (HttpStatusCode, string) Route(HttpRequestMessage r, Func<HttpRequestMessage, (HttpStatusCode, string)?> custom)
    {
        if (custom(r) is { } c) return c;
        var path = r.RequestUri!.AbsolutePath;
        if (path.Contains("/product_families/")) return (HttpStatusCode.OK, Plans);
        if (path.Contains("/customers/lookup")) return (HttpStatusCode.OK, Customer);
        return (HttpStatusCode.NotFound, "{}");
    }

    [TestMethod]
    public async Task Subscribe_ReturnsHeldSubscriptionWithoutWriting()
    {
        var stub = new Stub(r => Route(r, req => req.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? (HttpStatusCode.OK, SubList("pro", "active")) : null));
        var dto = await Create(stub).SubscribeAsync(Shopper, "pro");
        Assert.AreEqual("pro", dto.PlanHandle);
        Assert.IsFalse(stub.Calls.Exists(c => c.StartsWith("POST")), string.Join(",", stub.Calls));
    }

    [TestMethod]
    public async Task Subscribe_RefusedWriteIsSettledByRead()
    {
        var listCalls = 0;
        var stub = new Stub(r => Route(r, req =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && p.EndsWith("/subscriptions.json"))
                return (HttpStatusCode.UnprocessableEntity, """{"errors":["dup"]}""");
            if (p.EndsWith("/customers/7/subscriptions.json"))
                return (HttpStatusCode.OK, listCalls++ == 0 ? "[]" : SubList("pro", "active"));
            return null;
        }));
        var dto = await Create(stub).SubscribeAsync(Shopper, "pro");
        Assert.AreEqual(9, dto.Id);
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlanIsRejectedBeforeAnyWrite()
    {
        var stub = new Stub(r => Route(r, _ => null));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => Create(stub).SubscribeAsync(Shopper, "nope"));
        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Exists(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Cancel_AlreadyCanceledIsSuccessWithoutWriting()
    {
        var stub = new Stub(r => Route(r, req => req.RequestUri!.AbsolutePath.EndsWith("/customers/7/subscriptions.json")
            ? (HttpStatusCode.OK, SubList("pro", "canceled")) : null));
        var dto = await Create(stub).CancelAsync(Shopper, 9);
        Assert.AreEqual("canceled", dto.State);
        Assert.IsFalse(stub.Calls.Exists(c => c.StartsWith("DELETE")));
    }

    [TestMethod]
    public async Task Switch_ToCurrentPlanIsSuccessWithoutWriting()
    {
        var stub = new Stub(r => Route(r, req => req.RequestUri!.AbsolutePath.EndsWith("/customers/7/subscriptions.json")
            ? (HttpStatusCode.OK, SubList("basic", "active")) : null));
        var dto = await Create(stub).SwitchPlanAsync(Shopper, 9, "basic");
        Assert.AreEqual("basic", dto.PlanHandle);
        Assert.IsFalse(stub.Calls.Exists(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Cancel_SubscriptionOfSomeoneElseIsNotFound()
    {
        var stub = new Stub(r => Route(r, req => req.RequestUri!.AbsolutePath.EndsWith("/customers/7/subscriptions.json")
            ? (HttpStatusCode.OK, "[]") : null));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => Create(stub).CancelAsync(Shopper, 9));
        Assert.AreEqual(404, ex.StatusCode);
    }
}
