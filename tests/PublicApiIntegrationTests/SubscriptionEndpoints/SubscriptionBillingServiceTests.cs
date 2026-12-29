using System;
using System.Collections.Generic;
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
public class SubscriptionBillingServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> Calls { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var r = _responder(request);
            r.RequestMessage = request;
            return Task.FromResult(r);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string Plans =
        """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}}]""";
    private const string Customer = """{"customer":{"id":42,"reference":"u1"}}""";
    private const string LiveSub =
        """{"subscription":{"id":7,"state":"active","product_price_in_cents":29900,"product":{"handle":"eshop-pro","name":"Pro"}}}""";

    private static MaxioSubscriptionBillingService NewService(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
        };
        options.Server.Production.Us.Site = "test-site";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionBillingService(client, settings, new SubscriptionTurns(), NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static readonly BillingUser User = new("u1", "jane.doe@example.com", "jane.doe@example.com");

    [TestMethod]
    public async Task Subscribe_WhenLiveSubscriptionToPlanExists_ReturnsItWithoutWriting()
    {
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => Json(HttpStatusCode.OK, Plans),
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/42/subscriptions") => Json(HttpStatusCode.OK, "[" + LiveSub + "]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        });

        var view = await NewService(handler).SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(7, view.SubscriptionId);
        Assert.IsTrue(view.Active);
        Assert.IsFalse(handler.Calls.Exists(c => c.StartsWith("POST")), string.Join(", ", handler.Calls));
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyWrite()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, Plans));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() =>
            NewService(handler).SubscribeAsync(User, "not-a-plan", CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.BadRequest, ex.Status);
        Assert.IsFalse(handler.Calls.Exists(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Cancel_OfSomeoneElsesSubscription_IsNotFoundAndNothingIsSent()
    {
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/42/subscriptions") => Json(HttpStatusCode.OK, "[" + LiveSub + "]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() =>
            NewService(handler).CancelAsync(User, 999, CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.NotFound, ex.Status);
        Assert.IsFalse(handler.Calls.Exists(c => c.StartsWith("DELETE") || c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Cancel_WriteIsSentOnceEvenWhenProviderAnswers503()
    {
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/42/subscriptions") => Json(HttpStatusCode.OK, "[" + LiveSub + "]"),
            var p when req.Method != HttpMethod.Get && p.Contains("/subscriptions/7") => Json(HttpStatusCode.ServiceUnavailable, "{}"),
            var p when p.Contains("/subscriptions/7") => Json(HttpStatusCode.OK, LiveSub),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() =>
            NewService(handler).CancelAsync(User, 7, CancellationToken.None));

        Assert.IsTrue((int)ex.Status >= 500);
        Assert.AreEqual(1, handler.Calls.FindAll(c => c.StartsWith("DELETE") || c.StartsWith("POST")).Count, string.Join(", ", handler.Calls));
    }

    [TestMethod]
    public void MaxioSettings_RequireKeySubdomainAndFamily()
    {
        Assert.IsFalse(MaxioSettings.IsValid(new MaxioSettings()));
        Assert.IsFalse(MaxioSettings.IsValid(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" }));
        Assert.IsTrue(MaxioSettings.IsValid(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }));
        Assert.IsTrue(MaxioSettings.IsValid(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "https://example.test" }));
    }
}
