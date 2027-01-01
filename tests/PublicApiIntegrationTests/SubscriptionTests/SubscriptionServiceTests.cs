using System;
using System.Collections.Generic;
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
public class SubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _respond;
        public List<string> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, (HttpStatusCode, string)> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var (status, json) = _respond(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static SubscriptionService Build(Stub stub)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub),
            new MaxioAdvancedBillingClientOptions { BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" } });
        return new SubscriptionService(client, Options.Create(new MaxioSettings { ProductFamilyHandle = "fam" }),
            new InFlight(), null!, NullLogger<SubscriptionService>.Instance);
    }

    private static readonly Shopper Alice = new("user-1", "a@example.com", "a", "eShop");
    private const string Plans = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900}},{"product":{"id":2,"handle":"basic-plan","name":"Basic","price_in_cents":2900}}]""";
    private const string Customer = """{"customer":{"id":7,"reference":"user-1"}}""";

    [TestMethod]
    public async Task Subscribe_ToPlanNotOffered_IsRefusedWithoutAnyWrite()
    {
        var stub = new Stub(r => (HttpStatusCode.OK, Plans));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => Build(stub).SubscribeAsync(Alice, "other"));
        Assert.AreEqual(SubscriptionFailure.NotOffered, ex.Failure);
        Assert.IsFalse(stub.Calls.Exists(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Subscribe_WhenUserAlreadyHoldsLivePlan_ReturnsItWithoutWriting()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("products.json") => (HttpStatusCode.OK, Plans),
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, Customer),
            var p when p.Contains("subscriptions.json") => (HttpStatusCode.OK,
                """[{"subscription":{"id":55,"state":"active","product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900}}}]"""),
            _ => (HttpStatusCode.InternalServerError, "{}"),
        });
        var dto = await Build(stub).SubscribeAsync(Alice, "eshop-pro");
        Assert.AreEqual(55, dto.SubscriptionId);
        Assert.IsFalse(stub.Calls.Exists(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Cancel_OfSomeoneElsesSubscription_IsNotFoundAndWritesNothing()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, Customer),
            var p when p.Contains("subscriptions.json") => (HttpStatusCode.OK,
                """[{"subscription":{"id":55,"state":"active","product":{"handle":"eshop-pro"}}}]"""),
            _ => (HttpStatusCode.InternalServerError, "{}"),
        });
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => Build(stub).CancelAsync(Alice, 999));
        Assert.AreEqual(SubscriptionFailure.NotFound, ex.Failure);
        Assert.IsFalse(stub.Calls.Exists(c => c.StartsWith("DELETE")));
    }

    [TestMethod]
    public async Task Cancel_WhenConnectionDropsAfterWrite_ReconcilesFromWhatUserHolds()
    {
        var deleted = false;
        var stub = new Stub(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("customers/lookup")) return (HttpStatusCode.OK, Customer);
            if (r.Method == HttpMethod.Delete) { deleted = true; throw new HttpRequestException("reset"); }
            var state = deleted ? "canceled" : "active";
            return (HttpStatusCode.OK, "[{\"subscription\":{\"id\":55,\"state\":\"" + state + "\",\"product\":{\"handle\":\"eshop-pro\"}}}]");
        });
        var dto = await Build(stub).CancelAsync(Alice, 55);
        Assert.AreEqual("canceled", dto.State);
    }
}
