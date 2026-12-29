using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _route;
        public List<(HttpMethod Method, string Path)> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, (HttpStatusCode, string)> route) => _route = route;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath));
            var (status, json) = _route(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private const string Plans = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"id":2,"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";
    private const string Customer = """{"customer":{"id":10,"reference":"user-1","first_name":"a","last_name":"b","email":"a@b.c"}}""";

    private static string Sub(string handle, string state, string reference = "user-1") =>
        """{"subscription":{"id":99,"state":"@S","product_price_in_cents":100,"product":{"id":1,"handle":"@H","name":"P","price_in_cents":100},"customer":{"id":10,"reference":"@R"}}}"""
            .Replace("@S", state).Replace("@H", handle).Replace("@R", reference);

    private static SubscriptionService Service(Stub stub)
    {
        var settings = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
        };
        options.Server.Production.Us.Site = "s";
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, options);
        return new SubscriptionService(client, settings, new SubscriptionLocks(), NullLogger<SubscriptionService>.Instance);
    }

    private static readonly Caller User1 = new("user-1", "u", "u@x.io");

    [TestMethod]
    public async Task Subscribe_WhenAlreadyLiveOnPlan_ReturnsItWithoutWriting()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => (HttpStatusCode.OK, Plans),
            var p when p.StartsWith("/customers/lookup") => (HttpStatusCode.OK, Customer),
            var p when p.EndsWith("/subscriptions.json") && r.Method == HttpMethod.Get => (HttpStatusCode.OK, "[" + Sub("eshop-pro", "active") + "]"),
            _ => (HttpStatusCode.InternalServerError, "{}"),
        });

        var dto = await Service(stub).SubscribeAsync(User1, "eshop-pro", default);

        Assert.AreEqual(99, dto.Id);
        Assert.AreEqual("eshop-pro", dto.PlanHandle);
        Assert.IsFalse(stub.Calls.Any(c => c.Method != HttpMethod.Get), "a repeat must not send a write");
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_Is422_AndNeverCallsMaxioWrites()
    {
        var stub = new Stub(_ => (HttpStatusCode.OK, Plans));
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Service(stub).SubscribeAsync(User1, "nope", default));
        Assert.AreEqual(422, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task Subscribe_ProviderFiveHundredThree_SendsWriteOnceAndFails()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => (HttpStatusCode.OK, Plans),
            var p when p.StartsWith("/customers/lookup") => (HttpStatusCode.OK, Customer),
            var p when p.EndsWith("/subscriptions.json") && r.Method == HttpMethod.Get => (HttpStatusCode.OK, "[]"),
            var p when p == "/subscriptions.json" && r.Method == HttpMethod.Post => (HttpStatusCode.ServiceUnavailable, "{}"),
            _ => (HttpStatusCode.NotFound, "{}"),
        });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Service(stub).SubscribeAsync(User1, "eshop-pro", default));

        Assert.AreEqual(502, ex.StatusCode);
        Assert.AreEqual(1, stub.Calls.Count(c => c.Method == HttpMethod.Post), "a write must be sent exactly once");
    }

    [TestMethod]
    public async Task Cancel_SubscriptionOfSomeoneElse_Is404_AndNeverDeletes()
    {
        var stub = new Stub(_ => (HttpStatusCode.OK, Sub("eshop-pro", "active", reference: "someone-else")));
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Service(stub).CancelAsync(User1, 99, default));
        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task Cancel_AlreadyCanceled_IsAnsweredByTheRead()
    {
        var stub = new Stub(_ => (HttpStatusCode.OK, Sub("eshop-pro", "canceled")));
        var dto = await Service(stub).CancelAsync(User1, 99, default);
        Assert.AreEqual("canceled", dto.State);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task Cancel_DroppedConnection_ReadsBackOnce_AndNeverResendsDelete()
    {
        var reads = 0;
        var stub = new Stub(r =>
        {
            if (r.Method == HttpMethod.Delete) throw new HttpRequestException("reset");
            return (HttpStatusCode.OK, Sub("eshop-pro", ++reads == 1 ? "active" : "canceled"));
        });
        var dto = await Service(stub).CancelAsync(User1, 99, default);
        Assert.AreEqual("canceled", dto.State);
        Assert.AreEqual(1, stub.Calls.Count(c => c.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public void Settings_MissingApiKey_FailsFastNamingTheKey()
    {
        var s = new MaxioSettings { Subdomain = "x", ProductFamilyHandle = "y" };
        var ex = Assert.ThrowsException<InvalidOperationException>(s.Validate);
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
