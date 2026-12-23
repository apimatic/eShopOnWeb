using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string BaseUrl = "https://billing.test";

    private readonly StubHandler _handler = new();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-api-key",
        ProductFamilyHandle = "test-family",
        BaseUrl = BaseUrl
    };

    [Fact]
    public async Task ListPlansReadsTheConfiguredFamilyAndMapsProducts()
    {
        _handler.Respond("/product_families/handle:test-family/products.json", HttpStatusCode.OK, """
            [
              {"product":{"id":2,"name":"Pro Plan","handle":"pro","description":null,"price_in_cents":29900,"interval":1,"interval_unit":"month","initial_charge_in_cents":null,"trial_price_in_cents":null,"trial_interval":null,"trial_interval_unit":"month","archived_at":null,"require_credit_card":false}},
              {"product":{"id":1,"name":"Basic Plan","handle":"basic","description":"Starter","price_in_cents":2900,"interval":1,"interval_unit":"month","archived_at":null,"require_credit_card":true}},
              {"product":{"id":3,"name":"Retired","handle":"retired","price_in_cents":100,"interval":1,"interval_unit":"month","archived_at":"2026-01-01T00:00:00-05:00"}}
            ]
            """);
        _handler.Respond("/site.json", HttpStatusCode.OK, """{"site":{"id":1,"currency":"USD"}}""");

        var plans = await CreateGateway().ListPlansAsync();

        // Archived products are not offered; plans come back cheapest first.
        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle));
        var basic = plans[0];
        Assert.Equal("Basic Plan", basic.Name);
        Assert.Equal("Starter", basic.Description);
        Assert.Equal(2900, basic.PriceInCents);
        Assert.Equal("USD", basic.Currency);
        Assert.Equal(1, basic.Interval);
        Assert.Equal("month", basic.IntervalUnit);
        Assert.True(basic.RequiresPaymentMethod);
        Assert.False(plans[1].RequiresPaymentMethod);
        Assert.Null(plans[1].TrialIntervalUnit);

        var request = _handler.Requests[0];
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"{BaseUrl}/product_families/handle:test-family/products.json?per_page=200&page=1", request.Uri);
    }

    [Fact]
    public async Task AuthenticatesWithTheApiKeyAsBasicAuthUserName()
    {
        _handler.Respond("/customers/lookup.json", HttpStatusCode.NotFound, "");

        await CreateGateway().FindCustomerByReferenceAsync("shopper@example.com");

        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-api-key:x"));
        Assert.Equal(expected, _handler.Requests.Single().Authorization);
    }

    [Fact]
    public async Task ListPlansStillSucceedsWhenTheSiteCurrencyIsUnavailable()
    {
        _handler.Respond("/product_families/handle:test-family/products.json", HttpStatusCode.OK,
            """[{"product":{"name":"Pro","handle":"pro","price_in_cents":100,"interval":1,"interval_unit":"month"}}]""");
        _handler.Respond("/site.json", HttpStatusCode.NotFound, "");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Null(Assert.Single(plans).Currency);
    }

    [Fact]
    public async Task ListPlansFollowsPagination()
    {
        var fullPage = "[" + string.Join(",", Enumerable.Range(0, 200).Select(i =>
            $$$"""{"product":{"name":"P{{{i}}}","handle":"p-{{{i}}}","price_in_cents":{{{i}}},"interval":1,"interval_unit":"month"}}""")) + "]";
        _handler.Respond("/product_families/handle:test-family/products.json", HttpStatusCode.OK, fullPage, query: "page=1");
        _handler.Respond("/product_families/handle:test-family/products.json", HttpStatusCode.OK,
            """[{"product":{"name":"Last","handle":"last","price_in_cents":999,"interval":1,"interval_unit":"month"}}]""", query: "page=2");
        _handler.Respond("/site.json", HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Contains(plans, p => p.Handle == "last");
    }

    [Fact]
    public async Task CachesThePlanCatalog()
    {
        GivenOnePlan("pro");
        var cache = new MaxioPlanCatalogCache();

        await CreateGateway(cache).ListPlansAsync();
        await CreateGateway(cache).ListPlansAsync();
        var plan = await CreateGateway(cache).FindPlanAsync("PRO");

        Assert.NotNull(plan);
        Assert.Equal(1, _handler.Requests.Count(r => r.Path.EndsWith("/products.json")));
    }

    [Fact]
    public async Task DoesNotCacheWhenCachingIsDisabled()
    {
        GivenOnePlan("pro");
        _options.PlanCacheSeconds = 0;
        var cache = new MaxioPlanCatalogCache();

        await CreateGateway(cache).ListPlansAsync();
        await CreateGateway(cache).ListPlansAsync();

        Assert.Equal(2, _handler.Requests.Count(r => r.Path.EndsWith("/products.json")));
    }

    [Fact]
    public async Task FindPlanReturnsNullForHandleOutsideTheFamily()
    {
        GivenOnePlan("pro");

        Assert.Null(await CreateGateway().FindPlanAsync("something-else"));
    }

    [Fact]
    public async Task UnknownProductFamilyIsReportedAsMisconfiguration()
    {
        _handler.Respond("/product_families/handle:test-family/products.json", HttpStatusCode.NotFound, "");

        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => CreateGateway().ListPlansAsync());
    }

    [Fact]
    public async Task FindCustomerLooksUpByReference()
    {
        _handler.Respond("/customers/lookup.json", HttpStatusCode.OK,
            """{"customer":{"id":501,"reference":"shopper+tag@example.com","email":"shopper@example.com","first_name":"S"}}""");

        var customer = await CreateGateway().FindCustomerByReferenceAsync("shopper+tag@example.com");

        Assert.Equal(new BillingCustomer(501, "shopper+tag@example.com", "shopper@example.com"), customer);
        Assert.Equal($"{BaseUrl}/customers/lookup.json?reference=shopper%2Btag%40example.com", _handler.Requests.Single().Uri);
    }

    [Fact]
    public async Task FindCustomerReturnsNullWhenMaxioHasNone()
    {
        _handler.Respond("/customers/lookup.json", HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerByReferenceAsync("nobody@example.com"));
    }

    [Fact]
    public async Task CreateCustomerPostsTheDocumentedShape()
    {
        _handler.Respond("/customers.json", HttpStatusCode.Created,
            """{"customer":{"id":501,"reference":"shopper@example.com","email":"shopper@example.com"}}""");

        var customer = await CreateGateway().CreateCustomerAsync(
            new NewBillingCustomer("shopper@example.com", "shopper@example.com", "Ada", "Lovelace"));

        Assert.Equal(501, customer.Id);
        var request = _handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{BaseUrl}/customers.json", request.Uri);
        Assert.Equal("application/json", request.ContentType);
        AssertJsonEqual("""
            {"customer":{"first_name":"Ada","last_name":"Lovelace","email":"shopper@example.com","reference":"shopper@example.com"}}
            """, request.Body);
    }

    [Fact]
    public async Task CreateCustomerSurfacesValidationErrors()
    {
        _handler.Respond("/customers.json", HttpStatusCode.UnprocessableEntity,
            """{"errors":["Reference: must be unique - that value has been taken."]}""");

        var exception = await Assert.ThrowsAsync<BillingRequestRejectedException>(() => CreateGateway().CreateCustomerAsync(
            new NewBillingCustomer("shopper@example.com", "shopper@example.com", "Ada", "Lovelace")));

        Assert.Equal(new[] { "Reference: must be unique - that value has been taken." }, exception.Errors);
    }

    [Fact]
    public async Task CreateSubscriptionPostsTheDocumentedShape()
    {
        _handler.Respond("/subscriptions.json", HttpStatusCode.Created, SubscriptionJson(id: 900, state: "active"));

        var subscription = await CreateGateway().CreateSubscriptionAsync(new NewBillingSubscription(501, "pro", "eshop:501:pro:0"));

        var request = _handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{BaseUrl}/subscriptions.json", request.Uri);
        AssertJsonEqual("""
            {"subscription":{"product_handle":"pro","customer_id":501,"reference":"eshop:501:pro:0","payment_collection_method":"remittance"}}
            """, request.Body);

        Assert.Equal(900, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal(501, subscription.CustomerId);
        Assert.Equal("pro", subscription.PlanHandle);
        Assert.Equal("Pro Plan", subscription.PlanName);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal("USD", subscription.Currency);
        Assert.Equal("month", subscription.IntervalUnit);
        Assert.Equal("remittance", subscription.PaymentCollectionMethod);
        // Maxio reports site-local timestamps; they are normalised to UTC.
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 10, 38, 43, TimeSpan.Zero), subscription.NextBillingAt);
        Assert.Equal(TimeSpan.Zero, subscription.NextBillingAt!.Value.Offset);
    }

    [Fact]
    public async Task CreateSubscriptionOmitsCollectionMethodWhenConfiguredEmpty()
    {
        _options.PaymentCollectionMethod = "";
        _handler.Respond("/subscriptions.json", HttpStatusCode.Created, SubscriptionJson(id: 900, state: "active"));

        await CreateGateway().CreateSubscriptionAsync(new NewBillingSubscription(501, "pro", "ref"));

        AssertJsonEqual("""{"subscription":{"product_handle":"pro","customer_id":501,"reference":"ref"}}""",
            _handler.Requests.Single().Body);
    }

    [Fact]
    public async Task CreateSubscriptionSurfacesMaxioErrors()
    {
        _handler.Respond("/subscriptions.json", HttpStatusCode.UnprocessableEntity,
            """{"errors":["No payment method was on file for the $29.00 balance"]}""");

        var exception = await Assert.ThrowsAsync<BillingRequestRejectedException>(() =>
            CreateGateway().CreateSubscriptionAsync(new NewBillingSubscription(501, "pro", "ref")));

        Assert.Equal("No payment method was on file for the $29.00 balance", exception.Message);
    }

    [Fact]
    public async Task ListCustomerSubscriptionsMapsEachSubscription()
    {
        _handler.Respond("/customers/501/subscriptions.json", HttpStatusCode.OK,
            $"[{SubscriptionJson(1, "canceled")},{SubscriptionJson(2, "active")}]");

        var subscriptions = await CreateGateway().ListCustomerSubscriptionsAsync(501);

        Assert.Equal(new long[] { 1, 2 }, subscriptions.Select(s => s.Id));
        Assert.True(subscriptions[0].HasEnded);
        Assert.Null(subscriptions[0].NextBillingAt);
        Assert.NotNull(subscriptions[1].NextBillingAt);
        Assert.Equal($"{BaseUrl}/customers/501/subscriptions.json?per_page=200&page=1", _handler.Requests.Single().Uri);
    }

    [Fact]
    public async Task FindSubscriptionByReferenceReturnsNullOn404()
    {
        _handler.Respond("/subscriptions/lookup.json", HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindSubscriptionByReferenceAsync("eshop:501:pro:0"));
        Assert.Equal($"{BaseUrl}/subscriptions/lookup.json?reference=eshop%3A501%3Apro%3A0", _handler.Requests.Single().Uri);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task UpstreamFailuresBecomeBillingUnavailable(HttpStatusCode statusCode)
    {
        _handler.Respond("/customers/lookup.json", statusCode, "HTTP Basic: Access denied.");

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() =>
            CreateGateway().FindCustomerByReferenceAsync("shopper@example.com"));

        // Upstream detail stays in the log; callers get a neutral message.
        Assert.Equal(MaxioBillingGateway.UnavailableMessage, exception.Message);
    }

    [Fact]
    public async Task NetworkFailuresBecomeBillingUnavailable()
    {
        _handler.Throw(new HttpRequestException("connection refused"));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerByReferenceAsync("shopper@example.com"));
    }

    [Fact]
    public async Task UnparseableResponsesBecomeBillingUnavailable()
    {
        _handler.Respond("/customers/lookup.json", HttpStatusCode.OK, "<html>maintenance</html>");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerByReferenceAsync("shopper@example.com"));
    }

    [Fact]
    public async Task CallerCancellationIsNotMasked()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        _handler.Throw(new OperationCanceledException(cancellation.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateGateway().FindCustomerByReferenceAsync("shopper@example.com", cancellation.Token));
    }

    [Fact]
    public async Task MakesNoCallWhenNotConfigured()
    {
        _options.ApiKey = "";

        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => CreateGateway().ListPlansAsync());
        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => CreateGateway().FindCustomerByReferenceAsync("x"));

        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task UsesBaseUrlVerbatimIncludingAPathPrefix()
    {
        _options.BaseUrl = "http://localhost:8089/maxio-mock";
        _options.Subdomain = "ignored-when-base-url-is-set";
        _handler.Respond("/maxio-mock/customers/lookup.json", HttpStatusCode.NotFound, "");

        await CreateGateway().FindCustomerByReferenceAsync("a");

        Assert.Equal("http://localhost:8089/maxio-mock/customers/lookup.json?reference=a", _handler.Requests.Single().Uri);
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com/customers/lookup.json?reference=a")]
    [InlineData("US", "https://acme.chargify.com/customers/lookup.json?reference=a")]
    [InlineData("eu", "https://acme.ebilling.maxio.com/customers/lookup.json?reference=a")]
    public async Task DerivesTheBaseAddressFromTheSubdomainWhenBaseUrlIsNotSet(string? environment, string expectedUri)
    {
        _options.BaseUrl = null;
        _options.Subdomain = "acme";
        _options.Environment = environment;
        _handler.Respond("/customers/lookup.json", HttpStatusCode.NotFound, "");

        await CreateGateway().FindCustomerByReferenceAsync("a");

        Assert.Equal(expectedUri, _handler.Requests.Single().Uri);
    }

    private void GivenOnePlan(string handle)
    {
        _handler.Respond("/product_families/handle:test-family/products.json", HttpStatusCode.OK,
            $$$"""[{"product":{"name":"Plan","handle":"{{{handle}}}","price_in_cents":100,"interval":1,"interval_unit":"month"}}]""");
        _handler.Respond("/site.json", HttpStatusCode.OK, """{"site":{"currency":"USD"}}""");
    }

    private MaxioBillingGateway CreateGateway(MaxioPlanCatalogCache? cache = null)
    {
        var monitor = Substitute.For<IOptionsMonitor<MaxioOptions>>();
        monitor.CurrentValue.Returns(_options);
        return new MaxioBillingGateway(new HttpClient(_handler), monitor, cache ?? new MaxioPlanCatalogCache(),
            NullLogger<MaxioBillingGateway>.Instance);
    }

    // Shape and values as returned by a Maxio sandbox site (trimmed to the fields of interest).
    private static string SubscriptionJson(long id, string state) => $$$"""
        {"subscription":{"id":{{{id}}},"state":"{{{state}}}","reference":"eshop:501:pro:0","currency":"USD",
          "product_price_in_cents":29900,"balance_in_cents":29900,"payment_collection_method":"remittance",
          "current_period_started_at":"2026-12-23T15:38:43+05:00","current_period_ends_at":"2027-01-23T15:38:43+05:00",
          "next_assessment_at":"2027-01-23T15:38:43+05:00","activated_at":"2026-12-23T15:38:45+05:00",
          "created_at":"2026-12-23T15:38:43+05:00","canceled_at":null,
          "customer":{"id":501,"reference":"shopper@example.com","email":"shopper@example.com"},
          "product":{"id":7,"name":"Pro Plan","handle":"pro","price_in_cents":29900,"interval":1,"interval_unit":"month"} } }
        """;

    private static void AssertJsonEqual(string expected, string? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(Normalize(expected), Normalize(actual));

        static string Normalize(string json) => JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement);
    }

    private sealed record RecordedRequest(HttpMethod Method, string Uri, string Path, string? Authorization, string? ContentType, string? Body);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly List<(string Path, string? Query, HttpStatusCode StatusCode, string Body)> _responses = new();
        private Exception? _exception;

        public List<RecordedRequest> Requests { get; } = new();

        public void Respond(string path, HttpStatusCode statusCode, string body, string? query = null)
            => _responses.Add((path, query, statusCode, body));

        public void Throw(Exception exception) => _exception = exception;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(new RecordedRequest(request.Method, uri.AbsoluteUri, uri.AbsolutePath,
                request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.MediaType,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            if (_exception is not null)
            {
                throw _exception;
            }

            foreach (var response in _responses)
            {
                if (uri.AbsolutePath == response.Path && (response.Query is null || uri.Query.Contains(response.Query)))
                {
                    return new HttpResponseMessage(response.StatusCode)
                    {
                        Content = new StringContent(response.Body, Encoding.UTF8, "application/json"),
                        RequestMessage = request
                    };
                }
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {uri}");
        }
    }
}
