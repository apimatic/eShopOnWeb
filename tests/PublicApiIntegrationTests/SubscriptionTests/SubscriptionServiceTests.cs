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
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionTests;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public List<string> Calls { get; } = new();
        public StubHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var (status, body) = _responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static SubscriptionService Build(StubHandler handler)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam", CallBudgetSeconds = 10 });
        return new SubscriptionService(client, settings, new StripedTurns(), NullLogger<SubscriptionService>.Instance);
    }

    private const string Plans = """[{"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900}}]""";

    [TestMethod]
    public async Task Subscribe_RejectsPlanNotOffered_WithoutTouchingCustomers()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.OK, Plans));
        var service = Build(handler);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => service.SubscribeAsync("a@b.c", "not-offered", default));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(handler.Calls.Any(c => c.Contains("customers") || c.Contains("subscriptions")));
    }

    [TestMethod]
    public async Task Subscribe_ReturnsExistingLiveSubscription_WithoutCreating()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => (HttpStatusCode.OK, Plans),
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, """{"customer":{"id":7,"reference":"a@b.c"}}"""),
            var p when p.Contains("customers/7/subscriptions") => (HttpStatusCode.OK,
                """[{"subscription":{"id":42,"state":"active","product_price_in_cents":29900,"product":{"handle":"eshop-pro","name":"Pro"}}}]"""),
            _ => (HttpStatusCode.InternalServerError, "{}"),
        });
        var service = Build(handler);

        var dto = await service.SubscribeAsync("a@b.c", "eshop-pro", default);

        Assert.AreEqual(42, dto.Id);
        Assert.IsFalse(handler.Calls.Any(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Cancel_OfSomeoneElsesSubscription_Answers404()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, """{"customer":{"id":7}}"""),
            var p when p.Contains("customers/7/subscriptions") => (HttpStatusCode.OK, "[]"),
            _ => (HttpStatusCode.InternalServerError, "{}"),
        });
        var service = Build(handler);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => service.CancelAsync("a@b.c", 99, default));

        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(handler.Calls.Any(c => c.StartsWith("DELETE")));
    }
}
