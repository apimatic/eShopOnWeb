using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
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
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _respond;

        public StubHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> respond) => _respond = respond;

        public List<(HttpMethod Method, string Url, string? Authorization, string? Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            var (status, json) = _respond(request);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static MaxioOptions Options(string? baseUrl = null) => new()
    {
        ApiKey = "test-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family",
        BaseUrl = baseUrl
    };

    private static MaxioBillingGateway Gateway(HttpMessageHandler handler, MaxioOptions? options = null) =>
        new(new HttpClient(handler), Microsoft.Extensions.Options.Options.Create(options ?? Options()),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBillingGateway>.Instance);

    private const string Site = """{"site":{"currency":"USD","relationship_invoicing_enabled":true}}""";

    private const string Subscription = """
        {"subscription":{"id":7,"state":"active","product_price_in_cents":29900,"currency":"USD",
        "next_assessment_at":"2030-01-31T10:00:00-05:00","current_period_ends_at":"2030-01-31T10:00:00-05:00",
        "payment_collection_method":"remittance",
        "product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
        """;

    [Theory]
    [InlineData(null, "https://test-site.chargify.com/customers/lookup.json?reference=a%3Ab")]
    [InlineData("http://localhost:9999/mock", "http://localhost:9999/mock/customers/lookup.json?reference=a%3Ab")]
    [InlineData("https://other.example/", "https://other.example/customers/lookup.json?reference=a%3Ab")]
    public async Task UsesBaseUrlWhenSetAndOtherwiseTheSubdomain(string? baseUrl, string expected)
    {
        var handler = new StubHandler(_ => (HttpStatusCode.OK, """{"customer":{"id":1,"reference":"a:b"}}"""));

        await Gateway(handler, Options(baseUrl)).FindCustomerAsync("a:b");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(expected, request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), request.Authorization);
    }

    [Fact]
    public async Task ReportsAMissingCustomerOnlyAfterConfirmingTheSiteAnswers()
    {
        var notAMaxioSite = new StubHandler(_ => (HttpStatusCode.NotFound, ""));

        await Assert.ThrowsAsync<BillingException>(() => Gateway(notAMaxioSite).FindCustomerAsync("x"));

        var realSite = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("site.json")
            ? (HttpStatusCode.OK, Site)
            : (HttpStatusCode.NotFound, ""));

        Assert.Null(await Gateway(realSite).FindCustomerAsync("x"));
    }

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamilySkippingArchivedOnes()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("site.json")
            ? (HttpStatusCode.OK, Site)
            : (HttpStatusCode.OK, """
                [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
                 {"product":{"handle":"old","name":"Old","price_in_cents":100,"interval":1,"interval_unit":"month","archived_at":"2020-01-01T00:00:00Z"}}]
                """));

        var plan = Assert.Single(await Gateway(handler).ListPlansAsync());

        Assert.Equal(("pro", 299m, "USD", "month"), (plan.Handle, plan.Price, plan.Currency, plan.IntervalUnit));
        Assert.Contains(handler.Requests, r => r.Url ==
            "https://test-site.chargify.com/product_families/handle:test-family/products.json?page=1&per_page=200");
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesAnInvoiceBilledSubscriptionSuitedToTheSite(bool relationshipInvoicing, string method)
    {
        var handler = new StubHandler(r => r.Method == HttpMethod.Post
            ? (HttpStatusCode.Created, Subscription)
            : (HttpStatusCode.OK, Site.Replace("true", relationshipInvoicing ? "true" : "false")));

        var created = await Gateway(handler).CreateSubscriptionAsync(5, "pro", "ref-1");

        var post = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("https://test-site.chargify.com/subscriptions.json", post.Url);
        Assert.Equal("""{"subscription":{"product_handle":"pro","customer_id":5,"reference":"ref-1","payment_collection_method":"METHOD"}}"""
            .Replace("METHOD", method), post.Body);
        Assert.Equal((7L, "active", "pro", 299m), (created.Id, created.State, created.PlanHandle, created.Price));
        Assert.Equal(DateTimeOffset.Parse("2030-01-31T10:00:00-05:00"), created.NextBillingAt);
    }

    [Fact]
    public async Task ReadsEveryPageOfSubscriptions()
    {
        var full = "[" + string.Join(",", Enumerable.Repeat(Subscription, 200)) + "]";
        var handler = new StubHandler(r => r.RequestUri!.Query.Contains("page=1&")
            ? (HttpStatusCode.OK, full)
            : (HttpStatusCode.OK, $"[{Subscription}]"));

        var subscriptions = await Gateway(handler).ListSubscriptionsAsync(5);

        Assert.Equal(201, subscriptions.Count);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RecognisesADuplicateReference()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.UnprocessableEntity,
            """{"errors":["Reference: must be unique - that value has been taken."]}"""));

        await Assert.ThrowsAsync<DuplicateBillingReferenceException>(
            () => Gateway(handler).CreateCustomerAsync(new("r", "f", "l", "e@example.com")));
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"errors":["Nope."]}""", BillingFailure.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.", BillingFailure.Misconfigured)]
    [InlineData(HttpStatusCode.TooManyRequests, "", BillingFailure.Unavailable)]
    [InlineData(HttpStatusCode.InternalServerError, "<html></html>", BillingFailure.Unavailable)]
    [InlineData(HttpStatusCode.OK, "not json", BillingFailure.Unavailable)]
    public async Task ClassifiesFailures(HttpStatusCode status, string body, BillingFailure expected)
    {
        var handler = new StubHandler(_ => (status, body));

        var exception = await Assert.ThrowsAsync<BillingException>(
            () => Gateway(handler).CreateCustomerAsync(new("r", "f", "l", "e@example.com")));

        Assert.Equal(expected, exception.Failure);
    }

    [Fact]
    public async Task ReportsUnreachableBillingAsUnavailable()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("no route"));

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway(handler).ListSubscriptionsAsync(1));

        Assert.Equal(BillingFailure.Unavailable, exception.Failure);
    }

    [Fact]
    public async Task FailsWithoutCallingOutWhenNotConfigured()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.OK, "{}"));

        var exception = await Assert.ThrowsAsync<BillingException>(
            () => Gateway(handler, new MaxioOptions()).ListPlansAsync());

        Assert.Equal(BillingFailure.Misconfigured, exception.Failure);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("GET", 3)]
    [InlineData("POST", 1)]
    public async Task RetriesReadsButNeverWrites(string method, int expectedAttempts)
    {
        var handler = new StubHandler(_ => (HttpStatusCode.ServiceUnavailable, ""));
        var client = new HttpClient(new MaxioRetryHandler(TimeSpan.Zero) { InnerHandler = handler });

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "https://example.test/"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(expectedAttempts, handler.Requests.Count);
    }
}
