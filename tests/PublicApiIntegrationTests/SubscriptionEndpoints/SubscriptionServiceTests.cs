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
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    private const string User = "jane.doe@example.com";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string Plans = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900}},{"product":{"id":2,"handle":"basic-plan","name":"Basic","price_in_cents":2900}}]""";
    private const string Customer = """{"customer":{"id":7,"reference":"jane.doe@example.com"}}""";

    private static MaxioSubscriptionService NewService(StubHandler handler)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions { BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" } });
        return new MaxioSubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "fam" },
            new SubscriptionTurns(), NullLogger<MaxioSubscriptionService>.Instance);
    }

    [TestMethod]
    public async Task Subscribe_RejectsPlanTheFamilyDoesNotOffer_WithoutAnyWrite()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.Contains("products") ? Json(HttpStatusCode.OK, Plans) : Json(HttpStatusCode.OK, "{}"));

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => NewService(handler).SubscribeAsync(User, "not-a-plan", CancellationToken.None));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(handler.Requests.Any(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task Subscribe_SendsTheWriteOnce_EvenWhenMaxioAnswers503()
    {
        var handler = new StubHandler(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("products")) return Json(HttpStatusCode.OK, Plans);
            if (path.Contains("lookup")) return Json(HttpStatusCode.OK, Customer);
            if (path.Contains("/customers/7/subscriptions")) return Json(HttpStatusCode.OK, "[]");
            return Json(HttpStatusCode.ServiceUnavailable, "{}");
        });

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => NewService(handler).SubscribeAsync(User, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(502, ex.StatusCode);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_ReturnsExistingLiveSubscription_WithoutCreatingAnother()
    {
        const string live = """[{"subscription":{"id":99,"state":"active","product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900},"customer":{"id":7}}}]""";
        var handler = new StubHandler(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("products")) return Json(HttpStatusCode.OK, Plans);
            if (path.Contains("lookup")) return Json(HttpStatusCode.OK, Customer);
            return Json(HttpStatusCode.OK, live);
        });

        var (sub, created) = await NewService(handler).SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.IsFalse(created);
        Assert.AreEqual(99, sub.SubscriptionId);
        Assert.IsFalse(handler.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Cancel_OfAnotherUsersSubscription_Answers404AndNeverWrites()
    {
        const string foreign = """{"subscription":{"id":5,"state":"active","product":{"handle":"eshop-pro"},"customer":{"id":8}}}""";
        var handler = new StubHandler(r =>
            r.RequestUri!.AbsolutePath.Contains("lookup") ? Json(HttpStatusCode.OK, Customer) : Json(HttpStatusCode.OK, foreign));

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => NewService(handler).CancelAsync(User, 5, CancellationToken.None));

        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(handler.Requests.Any(r => r.Method == HttpMethod.Delete));
    }
}
