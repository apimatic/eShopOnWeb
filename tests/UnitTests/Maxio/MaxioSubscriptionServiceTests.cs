using System.Collections.Concurrent;
using System.Net;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioSubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public ConcurrentBag<string> Requests { get; } = new();
        public Func<HttpRequestMessage, (HttpStatusCode, string)>? Override { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");
            var path = request.RequestUri.AbsolutePath;
            await Task.Delay(50, ct); // widen the race window for the concurrency test
            var (status, body) = Override?.Invoke(request) ?? Default(request.Method, path);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }

        public static (HttpStatusCode, string) Default(HttpMethod method, string path)
        {
            if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
                return (HttpStatusCode.OK, "[{\"product\":{\"id\":1,\"handle\":\"plan-a\",\"name\":\"Plan A\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path.EndsWith("/customers/lookup.json")) return (HttpStatusCode.NotFound, "{}");
            if (method == HttpMethod.Post && path.EndsWith("/customers.json")) return (HttpStatusCode.Created, "{\"customer\":{\"id\":11}}");
            if (method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
                return (HttpStatusCode.Created, "{\"subscription\":{\"id\":22,\"state\":\"active\",\"product_price_in_cents\":2900}}");
            if (path.Contains("/subscriptions/22.json"))
                return (HttpStatusCode.OK, "{\"subscription\":{\"id\":22,\"state\":\"active\",\"product_price_in_cents\":2900}}");
            return (HttpStatusCode.NotFound, "{}");
        }
    }

    private static MaxioAdvancedBillingClient NewClient(StubHandler handler, string? baseUrl = null)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled(),
        };
        if (baseUrl is null) options.Server.Production.Us.Site = "acme";
        else options.Server.Production.Us.BaseUrl = baseUrl;
        return new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
    }

    private static MaxioSubscriptionService NewService(MaxioAdvancedBillingClient client, string dbName)
    {
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(dbName).Options);
        var options = Options.Create(new MaxioOptions { ApiKey = "k", Subdomain = "acme", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionService(client, db, options, NullLogger<MaxioSubscriptionService>.Instance);
    }

    [Fact]
    public async Task ConcurrentSubscribe_CreatesOneCustomerAndOneSubscription()
    {
        var handler = new StubHandler();
        var client = NewClient(handler);
        var db = Guid.NewGuid().ToString();

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            try { return (await NewService(client, db).SubscribeAsync("u1", "a.b@x.com", "a.b@x.com", "plan-a", default)).Outcome.ToString(); }
            catch (SubscriptionServiceException e) { return e.Failure.ToString(); }
        }));

        Assert.Equal(1, handler.Requests.Count(r => r.StartsWith("POST") && r.Contains("/customers.json")));
        Assert.Equal(1, handler.Requests.Count(r => r.StartsWith("POST") && r.Contains("/subscriptions.json")));
        Assert.Single(results, r => r == "Created");

        // a later repeat returns the existing subscription and makes no further write
        var again = await NewService(client, db).SubscribeAsync("u1", "a.b@x.com", "a.b@x.com", "plan-a", default);
        Assert.Equal(SubscribeOutcome.Existing, again.Outcome);
        Assert.Equal(1, handler.Requests.Count(r => r.StartsWith("POST") && r.Contains("/subscriptions.json")));
    }

    [Fact]
    public async Task UnknownPlan_IsRejectedBeforeAnyWrite()
    {
        var handler = new StubHandler();
        var ex = await Assert.ThrowsAsync<SubscriptionServiceException>(() =>
            NewService(NewClient(handler), Guid.NewGuid().ToString()).SubscribeAsync("u1", "a@x.com", "a", "not-offered", default));
        Assert.Equal(SubscriptionFailure.InvalidPlan, ex.Failure);
        Assert.DoesNotContain(handler.Requests, r => r.StartsWith("POST"));
    }

    [Fact]
    public async Task SubscriptionConnectionFailure_IsSettledByReference_NotReportedAsFailure()
    {
        var handler = new StubHandler();
        handler.Override = req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
                throw new HttpRequestException("connection reset");   // the write may have landed
            if (req.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json"))
                return (HttpStatusCode.OK, "{\"subscription\":{\"id\":22,\"state\":\"active\"}}");
            return StubHandler.Default(req.Method, req.RequestUri.AbsolutePath);
        };

        var result = await NewService(NewClient(handler), Guid.NewGuid().ToString())
            .SubscribeAsync("u2", "c@x.com", "c@x.com", "plan-a", default);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Contains(handler.Requests, r => r.Contains("/subscriptions/lookup.json"));
    }

    [Fact]
    public async Task BaseUrlOverride_IsUsedVerbatim()
    {
        var handler = new StubHandler();
        await NewService(NewClient(handler, "https://billing.example.test/base"), Guid.NewGuid().ToString()).ListPlansAsync(default);
        Assert.All(handler.Requests, r => Assert.StartsWith("GET https://billing.example.test/base/", r));
    }

    [Theory]
    [InlineData(null, "acme", "fam", false)]
    [InlineData("k", null, "fam", false)]
    [InlineData("k", "acme", " ", false)]
    [InlineData("k", "acme", "fam", true)]
    public void Options_RequireKeySubdomainAndFamily(string? key, string? sub, string? fam, bool valid)
    {
        var result = new MaxioOptionsValidator().Validate(null, new MaxioOptions { ApiKey = key, Subdomain = sub, ProductFamilyHandle = fam });
        Assert.Equal(valid, result.Succeeded);
    }

    [Fact]
    public void Options_SubdomainNotNeededWhenBaseUrlSet()
    {
        var result = new MaxioOptionsValidator().Validate(null, new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "fam", BaseUrl = "https://x.test" });
        Assert.True(result.Succeeded);
    }
}
