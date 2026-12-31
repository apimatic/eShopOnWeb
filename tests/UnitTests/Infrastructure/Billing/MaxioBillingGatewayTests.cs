using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<(HttpMethod Method, string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.ToString(), body));
            return _respond(request);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static MaxioSettings Settings() =>
        new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "plans" };

    private static MaxioBillingGateway Gateway(StubHandler handler, MaxioSettings? settings = null) =>
        new(new HttpClient(handler), Options.Create(settings ?? Settings()),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBillingGateway>.Instance);

    [Theory]
    [InlineData(null, "https://acme.chargify.com/")]
    [InlineData("", "https://acme.chargify.com/")]
    [InlineData("http://localhost:9999", "http://localhost:9999/")]
    [InlineData("https://proxy.test/maxio/v1", "https://proxy.test/maxio/v1/")]
    [InlineData("https://acme.ebilling.maxio.com/", "https://acme.ebilling.maxio.com/")]
    public void BaseUrlOverridesTheSubdomain(string? baseUrl, string expected)
    {
        var settings = Settings();
        settings.BaseUrl = baseUrl;

        Assert.Equal(expected, settings.GetBaseAddress().AbsoluteUri);
    }

    [Fact]
    public async Task ListsPlansFromTheConfiguredFamilyByHandle()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("site.json")
            ? Json("""{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""")
            : Json("""
                [{"product":{"handle":"b","name":"B","price_in_cents":200,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
                 {"product":{"handle":"a","name":"A","price_in_cents":100,"interval":1,"interval_unit":"month","require_credit_card":true,"archived_at":null}},
                 {"product":{"handle":"old","name":"Old","price_in_cents":1,"archived_at":"2026-01-01T00:00:00Z"}},
                 {"product":{"handle":null,"name":"No handle","price_in_cents":1}}]
                """));

        var plans = await Gateway(handler).ListPlansAsync(CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, plans.Select(p => p.Handle));
        Assert.All(plans, p => Assert.Equal("EUR", p.Currency));
        Assert.True(plans[0].RequiresPaymentMethod);
        Assert.Contains(handler.Requests,
            r => r.Url == "https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200");
        var basic = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x"));
        Assert.All(handler.Requests, r => Assert.Equal(basic, r.Authorization));
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesAnInvoiceBilledSubscription(bool relationshipInvoicing, string collectionMethod)
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("site.json")
            ? Json($$$"""{"site":{"currency":"USD","relationship_invoicing_enabled":{{{(relationshipInvoicing ? "true" : "false")}}}}}""")
            : Json("""
                {"subscription":{"id":5,"state":"active","reference":"ref","currency":"USD","product_price_in_cents":2900,
                 "next_assessment_at":"2027-02-01T10:00:00+05:00","current_period_ends_at":"2027-02-01T10:00:00+05:00",
                 "customer":{"id":42},"product":{"handle":"pro","name":"Pro","price_in_cents":3900,"interval":1,"interval_unit":"month"}}}
                """, HttpStatusCode.Created));

        var subscription = await Gateway(handler).CreateSubscriptionAsync(42, "pro", "ref", CancellationToken.None);

        Assert.Equal(2900, subscription.PriceInCents);
        Assert.Equal(42, subscription.CustomerId);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 10, 0, 0, TimeSpan.FromHours(5)), subscription.NextBillingAt);
        var post = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        Assert.Equal("https://acme.chargify.com/subscriptions.json", post.Url);
        var sent = JsonDocument.Parse(post.Body!).RootElement.GetProperty("subscription");
        Assert.Equal("pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal(42, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("ref", sent.GetProperty("reference").GetString());
        Assert.Equal(collectionMethod, sent.GetProperty("payment_collection_method").GetString());
    }

    [Fact]
    public async Task LookupsReturnNothingOnNotFoundAndEncodeTheReference()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Null(await Gateway(handler).FindCustomerIdAsync("eshop:a+b@x.com", CancellationToken.None));
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshop%3Aa%2Bb%40x.com",
            handler.Requests.Single().Url);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, typeof(BillingRejectedException))]
    [InlineData(HttpStatusCode.Unauthorized, typeof(BillingConfigurationException))]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(BillingUnavailableException))]
    [InlineData(HttpStatusCode.InternalServerError, typeof(BillingUnavailableException))]
    public async Task TranslatesErrorStatuses(HttpStatusCode status, Type expected)
    {
        var handler = new StubHandler(_ => Json("""{"errors":["Nope."]}""", status));

        await Assert.ThrowsAsync(expected,
            () => Gateway(handler).CreateCustomerAsync("ref", new Subscriber("a@x.com", "a@x.com"), CancellationToken.None));
    }

    [Fact]
    public async Task TreatsATimeoutAsUnavailable()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException("timeout"));

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => Gateway(handler).FindCustomerIdAsync("ref", CancellationToken.None));
    }

    [Fact]
    public async Task MissingSettingsFailWithoutCallingAnything()
    {
        var handler = new StubHandler(_ => Json("{}"));

        await Assert.ThrowsAsync<BillingConfigurationException>(
            () => Gateway(handler, new MaxioSettings()).ListPlansAsync(CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("GET", 3)]
    [InlineData("POST", 1)]
    public async Task OnlyReadsAreRetried(string method, int expectedAttempts)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var client = new HttpClient(new MaxioRetryHandler { BaseDelay = TimeSpan.Zero, InnerHandler = handler });

        await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "https://acme.chargify.com/x.json"));

        Assert.Equal(expectedAttempts, handler.Requests.Count);
    }
}
