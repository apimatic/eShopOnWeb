using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public List<(HttpMethod Method, Uri Uri, string? Authorization, string? Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return _respond(request);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static MaxioOptions Options(string? baseUrl = null) => new()
    {
        ApiKey = "test-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family",
        BaseUrl = baseUrl
    };

    private static MaxioBillingGateway Gateway(HttpMessageHandler handler, MaxioOptions? options = null)
    {
        options ??= Options();
        var client = new HttpClient(handler) { BaseAddress = options.ResolveBaseAddress() };
        return new MaxioBillingGateway(client, Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<MaxioBillingGateway>.Instance);
    }

    [Fact]
    public async Task ListsTheConfiguredFamilyWithoutArchivedProducts()
    {
        var handler = new StubHandler(_ => Json("""
            [{"product":{"handle":"a","name":"A","price_in_cents":2900,"interval":1,"interval_unit":"month",
                         "require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"old","name":"Old","price_in_cents":100,"interval":1,"interval_unit":"month",
                         "require_credit_card":false,"archived_at":"2026-01-01T00:00:00+00:00"}}]
            """));

        var plans = await Gateway(handler).ListPlansAsync(default);

        var plan = Assert.Single(plans);
        Assert.Equal(("a", 2900L, "month"), (plan.Handle, plan.PriceInCents, plan.IntervalUnit));
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://test-site.chargify.com/product_families/handle:test-family/products.json?page=1&per_page=200",
            request.Uri.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999/mock/maxio")]
    [InlineData("http://localhost:9999/mock/maxio/")]
    public async Task UsesBaseUrlInPlaceOfTheSubdomain(string baseUrl)
    {
        var handler = new StubHandler(_ => Json("[]"));

        await Gateway(handler, Options(baseUrl)).ListPlansAsync(default);

        Assert.StartsWith("http://localhost:9999/mock/maxio/product_families/",
            Assert.Single(handler.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task SendsAnInvoicedSignupAndReadsTheResult()
    {
        var handler = new StubHandler(_ => Json("""
            {"subscription":{"id":7,"state":"active","reference":"u:pro:1","product_price_in_cents":29900,
              "currency":"USD","next_assessment_at":"2027-02-01T02:11:44+05:00","payment_collection_method":"remittance",
              "customer":{"id":42},"product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
            """, HttpStatusCode.Created));

        var subscription = await Gateway(handler).CreateSubscriptionAsync(new NewSubscription(42, "pro", "u:pro:1"), default);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://test-site.chargify.com/subscriptions.json", request.Uri.AbsoluteUri);
        var expected = JsonNode.Parse("""
            {"subscription":{"product_handle":"pro","customer_id":42,
             "payment_collection_method":"remittance","reference":"u:pro:1"}}
            """);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(request.Body!)), request.Body);
        Assert.Equal((7L, 42L, "pro", 29900L, "USD"),
            (subscription.Id, subscription.CustomerId, subscription.PlanHandle, subscription.PriceInCents, subscription.Currency));
        Assert.Equal(DateTimeOffset.Parse("2027-02-01T02:11:44+05:00"), subscription.NextBillingAt);
    }

    [Fact]
    public async Task SendsTheCustomerInSnakeCase()
    {
        var handler = new StubHandler(_ => Json("""{"customer":{"id":1,"reference":"u"}}""", HttpStatusCode.Created));

        await Gateway(handler).CreateCustomerAsync(new Subscriber("u", "u@example.com", "U", "Shopper"), default);

        var expected = JsonNode.Parse(
            """{"customer":{"first_name":"U","last_name":"Shopper","email":"u@example.com","reference":"u"}}""");
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(handler.Requests[0].Body!)), handler.Requests[0].Body);
    }

    [Fact]
    public async Task TreatsAMissingCustomerAsNull()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var customer = await Gateway(handler).FindCustomerByReferenceAsync("a+b@example.com", default);

        Assert.Null(customer);
        Assert.EndsWith("customers/lookup.json?reference=a%2Bb%40example.com", handler.Requests[0].Uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique - that value has been taken."]}""")]
    [InlineData("""{"errors":{"customer":"Reference: must be unique - that value has been taken."}}""")]
    public async Task CarriesMaxioErrorMessagesForARefusal(string body)
    {
        var handler = new StubHandler(_ => Json(body, HttpStatusCode.UnprocessableEntity));

        var error = await Assert.ThrowsAsync<BillingRequestRejectedException>(
            () => Gateway(handler).CreateSubscriptionAsync(new NewSubscription(1, "pro", "r"), default));

        Assert.Equal("Reference: must be unique - that value has been taken.", Assert.Single(error.Errors));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(BillingConfigurationException))]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(BillingUnavailableException))]
    [InlineData(HttpStatusCode.InternalServerError, typeof(BillingUnavailableException))]
    public async Task ClassifiesFailures(HttpStatusCode status, Type expected)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status));

        var error = await Record.ExceptionAsync(() => Gateway(handler).ListCustomerSubscriptionsAsync(1, default));

        Assert.IsType(expected, error);
    }

    [Fact]
    public async Task TreatsATimeoutAsUnavailable()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException());

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway(handler).ListPlansAsync(default));
    }

    [Fact]
    public async Task ReportsAnUnknownProductFamilyAsMisconfiguration()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway(handler).ListPlansAsync(default));
    }

    [Fact]
    public async Task SendsNothingWhenNotConfigured()
    {
        var handler = new StubHandler(_ => Json("[]"));
        var options = Options();
        options.ApiKey = "";

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway(handler, options).ListPlansAsync(default));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("GET", 3)]
    [InlineData("POST", 1)]
    public async Task RetriesReadsButNeverWrites(string method, int expectedAttempts)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var client = new HttpClient(new MaxioTransportHandler(new MaxioThrottle(), TimeSpan.Zero) { InnerHandler = handler });

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "http://maxio.test/x"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(expectedAttempts, handler.Requests.Count);
    }
}
