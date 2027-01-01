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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class MaxioSubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;
        public List<string> Calls { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content?.ReadAsStringAsync().Result;
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var response = _responder(request, body);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string ProductsJson =
        """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"id":2,"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";

    private static (MaxioSubscriptionService Service, StubHandler Handler) Build(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
        });
        var users = Substitute.For<UserManager<ApplicationUser>>(
            Substitute.For<IUserStore<ApplicationUser>>(), null, null, null, null, null, null, null, null);
        users.FindByNameAsync(Arg.Any<string>()).Returns(new ApplicationUser { Email = "u@example.com", UserName = "u@example.com" });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new MaxioSubscriptionService(client, new Converge(), settings, users, NullLogger<MaxioSubscriptionService>.Instance), handler);
    }

    [Fact]
    public async Task ListPlans_ReturnsPlansOfTheFamily()
    {
        var (service, _) = Build((req, _) => Json(HttpStatusCode.OK, ProductsJson));
        var catalog = await service.ListPlansAsync(CancellationToken.None);
        Assert.Equal(new[] { "eshop-pro", "basic-plan" }, catalog.Plans.Select(p => p.Handle));
        Assert.False(catalog.Truncated);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsBadRequestAndNothingIsWritten()
    {
        var (service, handler) = Build((req, _) => Json(HttpStatusCode.OK, ProductsJson));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => service.SubscribeAsync("u@example.com", "nope", CancellationToken.None));
        Assert.Equal(400, ex.HttpStatus);
        Assert.DoesNotContain(handler.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Subscribe_ExistingLiveSubscription_IsReturnedWithoutCreatingAnother()
    {
        var (service, handler) = Build((req, _) => req.RequestUri!.AbsolutePath switch
        {
            var p when p.StartsWith("/product_families/") && p.EndsWith("/products.json") => Json(HttpStatusCode.OK, ProductsJson),
            "/customers/lookup.json" => Json(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"eshop-user:u@example.com"}}"""),
            "/customers/7/subscriptions.json" => Json(HttpStatusCode.OK,
                """[{"subscription":{"id":99,"state":"active","product":{"handle":"eshop-pro","name":"Pro"},"product_price_in_cents":29900}}]"""),
            _ => Json(HttpStatusCode.NotFound, "{}"),
        });
        var sub = await service.SubscribeAsync("U@Example.com", "eshop-pro", CancellationToken.None);
        Assert.Equal(99, sub.SubscriptionId);
        Assert.DoesNotContain(handler.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Cancel_SubscriptionOfSomeoneElse_IsNotFound()
    {
        var (service, handler) = Build((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/customers/lookup.json" => Json(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"eshop-user:u@example.com"}}"""),
            "/customers/7/subscriptions.json" => Json(HttpStatusCode.OK, """[{"subscription":{"id":99,"state":"active"}}]"""),
            _ => Json(HttpStatusCode.NotFound, "{}"),
        });
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => service.CancelAsync("u@example.com", 12345, CancellationToken.None));
        Assert.Equal(404, ex.HttpStatus);
        Assert.DoesNotContain(handler.Calls, c => c.StartsWith("POST") || c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task Cancel_DroppedConnectionAfterProviderActed_IsStillTheSuccess()
    {
        var canceled = false;
        var (service, _) = Build((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/customers/lookup.json")
                return Json(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"eshop-user:u@example.com"}}""");
            if (path == "/customers/7/subscriptions.json")
                return Json(HttpStatusCode.OK, "[{\"subscription\":{\"id\":99,\"state\":\"" + (canceled ? "canceled" : "active") + "\"}}]");
            if (req.Method == HttpMethod.Delete || req.Method == HttpMethod.Post)
            {
                canceled = true; // the provider acted...
                throw new HttpRequestException("connection reset"); // ...but the answer never arrived
            }
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var sub = await service.CancelAsync("u@example.com", 99, CancellationToken.None);
        Assert.Equal("canceled", sub.State);
    }

    [Fact]
    public async Task Converge_ConcurrentCallersOfOneKey_WriteOnce()
    {
        var converge = new Converge();
        var stored = (string?)null;
        var writes = 0;
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => converge.Once("k",
            ct => Task.FromResult(stored),
            async ct => { await Task.Delay(20, ct); Interlocked.Increment(ref writes); stored = "v"; return "v"; },
            CancellationToken.None)));
        Assert.Equal(1, writes);
        Assert.All(results, r => Assert.Equal("v", r));
    }
}
