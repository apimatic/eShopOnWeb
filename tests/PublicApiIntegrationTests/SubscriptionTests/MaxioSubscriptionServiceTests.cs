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

namespace PublicApiIntegrationTests.SubscriptionTests;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public Stub(Func<HttpRequestMessage, (HttpStatusCode, string)> r) => _responder = r;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Calls) Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var (status, body) = _responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request
            });
        }
    }

    private const string Plans = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"id":2,"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";
    private const string Customer = """{"customer":{"id":11,"reference":"u1","email":"a.b@x.com"}}""";
    private const string LiveSub = """{"subscription":{"id":5,"state":"active","product":{"handle":"eshop-pro","name":"Pro"},"product_price_in_cents":29900}}""";

    private static (MaxioSubscriptionService Svc, Stub Stub) Build(Func<HttpRequestMessage, (HttpStatusCode, string)> responder)
    {
        var stub = new Stub(responder);
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub),
            new MaxioAdvancedBillingClientOptions { BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" } });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new MaxioSubscriptionService(client, settings, new Converge(), NullLogger<MaxioSubscriptionService>.Instance), stub);
    }

    private static readonly Subscriber User = new("u1", "a.b@x.com", "a.b@x.com");

    [TestMethod]
    public async Task Subscribe_UnofferedPlan_IsRejectedBeforeAnyWrite()
    {
        var (svc, stub) = Build(r => (HttpStatusCode.OK, r.RequestUri!.AbsolutePath.Contains("products") && r.RequestUri.Query.Contains("page=1") ? Plans : "[]"));

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => svc.SubscribeAsync(User, "not-offered"));

        Assert.AreEqual(SubscriptionFailure.BadRequest, ex.Failure);
        Assert.IsFalse(stub.Calls.Any(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Subscribe_RepeatWithLiveSubscription_ReturnsItWithoutCreatingAnother()
    {
        var (svc, stub) = Build(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/products.json") => r.RequestUri.Query.Contains("page=1") ? (HttpStatusCode.OK, Plans) : (HttpStatusCode.OK, "[]"),
            var p when p.Contains("/customers/lookup") => (HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/11/subscriptions") => (HttpStatusCode.OK, "[" + LiveSub + "]"),
            _ => (HttpStatusCode.InternalServerError, "{}")
        });

        var dto = await svc.SubscribeAsync(User, "eshop-pro");

        Assert.AreEqual(5, dto.Id);
        Assert.AreEqual("active", dto.State);
        Assert.IsFalse(stub.Calls.Any(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Cancel_SubscriptionOfAnotherUser_IsNotFound()
    {
        var (svc, stub) = Build(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/customers/lookup") => (HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/11/subscriptions") => (HttpStatusCode.OK, "[" + LiveSub + "]"),
            _ => (HttpStatusCode.InternalServerError, "{}")
        });

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => svc.CancelAsync(User, 999));

        Assert.AreEqual(SubscriptionFailure.NotFound, ex.Failure);
        Assert.IsFalse(stub.Calls.Any(c => c.StartsWith("DELETE")));
    }
}
