using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionTests;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Path)> Calls { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> r) => _responder = r;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath));
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private const string Plans = """[{"product":{"id":1,"handle":"plan-a","name":"A","price_in_cents":100,"interval":1,"interval_unit":"month"}},{"product":{"id":2,"handle":"plan-b","name":"B","price_in_cents":200}}]""";
    private const string Customer = """{"customer":{"id":7,"reference":"eshop-user:u"}}""";
    private const string OwnedSubs = """[{"subscription":{"id":42,"state":"active","product":{"id":1,"handle":"plan-a","name":"A","price_in_cents":100}}}]""";

    private static SubscriptionService Build(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new SubscriptionService(client, settings, null!, new SubscriptionTurns(), NullLogger<SubscriptionService>.Instance);
    }

    private static ClaimsPrincipal User() =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "u") }, "test"));

    private static HttpResponseMessage Route(HttpRequestMessage r, HttpResponseMessage? write)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.Contains("/product_families/")) return Json(HttpStatusCode.OK, Plans);
        if (path.EndsWith("/customers/lookup.json")) return Json(HttpStatusCode.OK, Customer);
        if (path.EndsWith("/customers/7/subscriptions.json")) return Json(HttpStatusCode.OK, OwnedSubs);
        return write ?? Json(HttpStatusCode.NotFound, "{}");
    }

    [TestMethod]
    public async Task Switch_ProviderUnavailable_IsCleanFiveXx_AndWriteSentOnce()
    {
        var handler = new StubHandler(r => Route(r, Json(HttpStatusCode.ServiceUnavailable, "{}")));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(handler).SwitchAsync(User(), 42, "plan-b", CancellationToken.None));
        Assert.IsTrue(ex.Status >= 500);
        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(1, handler.Calls.Count(c => c.Method == HttpMethod.Post || c.Method == HttpMethod.Put));
    }

    [TestMethod]
    public async Task Switch_DroppedConnection_IsCleanFiveXx_AndWriteSentOnce()
    {
        var handler = new StubHandler(r =>
        {
            if (r.Method == HttpMethod.Get) return Route(r, null);
            throw new HttpRequestException("connection reset");
        });
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(handler).SwitchAsync(User(), 42, "plan-b", CancellationToken.None));
        Assert.IsTrue(ex.Status >= 500);
        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(1, handler.Calls.Count(c => c.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task Switch_RefusalStays4xx()
    {
        var handler = new StubHandler(r => Route(r, Json(HttpStatusCode.UnprocessableEntity, """{"errors":["nope"]}""")));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(handler).SwitchAsync(User(), 42, "plan-b", CancellationToken.None));
        Assert.AreEqual(422, ex.Status);
        StringAssert.Contains(ex.Message, "nope");
    }

    [TestMethod]
    public async Task Cancel_NotOwned_Is404_AndNothingWritten()
    {
        var handler = new StubHandler(r => Route(r, null));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(handler).CancelAsync(User(), 999, CancellationToken.None));
        Assert.AreEqual(404, ex.Status);
        Assert.IsFalse(handler.Calls.Any(c => c.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task Switch_UnofferedPlan_Is400_BeforeAnyWrite()
    {
        var handler = new StubHandler(r => Route(r, null));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(handler).SwitchAsync(User(), 42, "not-offered", CancellationToken.None));
        Assert.AreEqual(400, ex.Status);
        Assert.IsFalse(handler.Calls.Any(c => c.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task Subscribe_RepeatOnLivePlan_ReturnsExisting_WithoutWriting()
    {
        var handler = new StubHandler(r => Route(r, null));
        var (sub, again) = await Build(handler).SubscribeAsync(User(), "plan-a", CancellationToken.None);
        Assert.IsTrue(again);
        Assert.AreEqual(42, sub.Id);
        Assert.IsFalse(handler.Calls.Any(c => c.Method != HttpMethod.Get));
    }
}
