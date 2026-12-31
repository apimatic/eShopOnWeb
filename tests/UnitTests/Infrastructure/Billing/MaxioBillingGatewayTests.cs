using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string Site = """{"site":{"currency":"USD","relationship_invoicing_enabled":true}}""";

    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-key",
        Subdomain = "acme",
        ProductFamilyHandle = "family"
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public List<(HttpMethod Method, string Url, string? Authorization, string? Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            return _respond(request);
        }
    }

    private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private MaxioBillingGateway Gateway(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        if (_options.TryGetBaseAddress(out var baseAddress)) client.BaseAddress = baseAddress;

        return new MaxioBillingGateway(client, Options.Create(_options),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBillingGateway>.Instance);
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com/")]
    [InlineData("", "https://acme.chargify.com/")]
    [InlineData("https://acme.ebilling.maxio.com", "https://acme.ebilling.maxio.com/")]
    [InlineData("http://localhost:9999/maxio/v1", "http://localhost:9999/maxio/v1/")]
    public void UsesBaseUrlWhenSetAndSubdomainOtherwise(string? baseUrl, string expected)
    {
        _options.BaseUrl = baseUrl;

        Assert.True(_options.TryGetBaseAddress(out var address));
        Assert.Equal(expected, address.AbsoluteUri);
    }

    [Fact]
    public async Task ListsUnarchivedProductsOfTheConfiguredFamily()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath == "/site.json"
            ? Reply(Site)
            : Reply("""
                [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month",
                             "require_credit_card":false,"archived_at":null}},
                 {"product":{"handle":"old","name":"Old","price_in_cents":100,"interval":1,"interval_unit":"month",
                             "archived_at":"2026-01-01T00:00:00-04:00"}}]
                """));

        var plan = Assert.Single(await Gateway(handler).ListPlansAsync(default));

        Assert.Equal(("pro", 29900L, "USD", "month"), (plan.Handle, plan.PriceInCents, plan.Currency, plan.IntervalUnit));
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200",
            handler.Requests[1].Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")),
            handler.Requests[1].Authorization);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task EnrollsOnInvoiceCollectionSuitedToTheSite(bool relationshipInvoicing, string expected)
    {
        var handler = new StubHandler(r => r.Method == HttpMethod.Get
            ? Reply(Site.Replace("true", relationshipInvoicing ? "true" : "false"))
            : Reply("""
                {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":29900,"currency":"USD",
                 "next_assessment_at":"2027-02-01T01:00:00+05:00","product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
                """, HttpStatusCode.Created));

        var subscription = await Gateway(handler).CreateSubscriptionAsync(new NewSubscription(42, "pro", "r"), default);

        Assert.Equal($$$"""{"subscription":{"product_handle":"pro","customer_id":42,"payment_collection_method":"{{{expected}}}","reference":"r"}}""",
            handler.Requests[1].Body);
        Assert.Equal(("pro", 29900L), (subscription.PlanHandle, subscription.PriceInCents));
        Assert.Equal(DateTimeOffset.Parse("2027-02-01T01:00:00+05:00"), subscription.NextBillingAt);
    }

    [Fact]
    public async Task TreatsAnUnknownReferenceAsNoCustomer()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Null(await Gateway(handler).FindCustomerAsync("eshop:a+b@example.com", default));
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshop%3Aa%2Bb%40example.com",
            handler.Requests[0].Url);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique - that value has been taken."]}""",
        "Reference: must be unique - that value has been taken.")]
    [InlineData("""{"errors":{"customer":"is invalid"}}""", "customer: is invalid")]
    public async Task ReportsValidationErrors(string body, string expected)
    {
        var handler = new StubHandler(_ => Reply(body, HttpStatusCode.UnprocessableEntity));

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() =>
            Gateway(handler).CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "a@b.com"), default));

        Assert.Equal(expected, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(BillingConfigurationException))]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(BillingUnavailableException))]
    [InlineData(HttpStatusCode.InternalServerError, typeof(BillingUnavailableException))]
    [InlineData(HttpStatusCode.Found, typeof(BillingUnavailableException))]
    public async Task ClassifiesFailures(HttpStatusCode status, Type expected)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status));

        var exception = await Assert.ThrowsAnyAsync<BillingException>(() =>
            Gateway(handler).ListSubscriptionsAsync(1, default));

        Assert.IsType(expected, exception);
    }

    [Fact]
    public async Task ReportsATimeoutAsUnavailable()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException());

        await Assert.ThrowsAsync<BillingUnavailableException>(() =>
            Gateway(handler).ListSubscriptionsAsync(1, default));
    }

    [Fact]
    public async Task ReportsMissingSettingsWithoutCallingOut()
    {
        _options.ApiKey = null;
        var handler = new StubHandler(_ => Reply("{}"));

        var exception = await Assert.ThrowsAsync<BillingConfigurationException>(() =>
            Gateway(handler).ListPlansAsync(default));

        Assert.Contains("Maxio:ApiKey", exception.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("GET", 3)]
    [InlineData("POST", 1)]
    public async Task RetriesReadsButNeverWrites(string method, int expectedAttempts)
    {
        var stub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var client = new HttpClient(new MaxioRetryHandler(TimeSpan.Zero) { InnerHandler = stub });

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "https://acme.test/x"));

        Assert.Equal(expectedAttempts, stub.Requests.Count);
    }
}
