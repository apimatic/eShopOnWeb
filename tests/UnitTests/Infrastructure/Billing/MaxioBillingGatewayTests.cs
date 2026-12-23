using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string SubscriptionJson = """
        {"subscription":{"id":7,"state":"active","reference":"r-1","product_price_in_cents":1234,"currency":"USD",
         "next_assessment_at":"2030-02-01T10:00:00-05:00","current_period_ends_at":"2030-02-01T10:00:00-05:00",
         "cancel_at_end_of_period":null,"created_at":"2030-01-01T10:00:00-05:00",
         "product":{"id":1,"name":"Gold","handle":"gold","price_in_cents":1234,"interval":1,"interval_unit":"month"}}}
        """;

    private readonly StubHandler _http = new();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family"
    };

    private MaxioBillingGateway Gateway() => new(
        new MaxioClient(new HttpClient(_http), Options.Create(_options), NullLogger<MaxioClient>.Instance),
        Options.Create(_options));

    [Theory]
    [InlineData(null, "https://test-site.chargify.com/")]
    [InlineData("us", "https://test-site.chargify.com/")]
    [InlineData("EU", "https://test-site.ebilling.maxio.com/")]
    public void BuildsTheBaseAddressFromTheSpecificationTemplates(string? environment, string expected)
    {
        _options.Environment = environment;

        Assert.Equal(expected, _options.ResolveBaseAddress().ToString());
    }

    [Theory]
    [InlineData("http://localhost:9999")]
    [InlineData("https://billing.internal/maxio/")]
    public async Task UsesTheBaseUrlOverrideAsGiven(string baseUrl)
    {
        _options.BaseUrl = baseUrl;
        _http.Reply(HttpStatusCode.OK, "[]");

        await Gateway().ListSubscriptionsAsync(5);

        Assert.Equal($"{baseUrl.TrimEnd('/')}/customers/5/subscriptions.json", _http.Requests.Single().Url);
    }

    [Fact]
    public async Task ListsLivePlansOfTheConfiguredFamily()
    {
        _http.Reply(HttpStatusCode.OK, """
            [{"product":{"id":2,"name":"Big","handle":"big","price_in_cents":900,"interval":1,"interval_unit":"month"}},
             {"product":{"id":3,"name":"Old","handle":"old","price_in_cents":1,"interval":1,"interval_unit":"month","archived_at":"2030-01-01T00:00:00Z"}},
             {"product":{"id":4,"name":"No handle","handle":null,"price_in_cents":1,"interval":1,"interval_unit":"month"}},
             {"product":{"id":5,"name":"Small","handle":"small","price_in_cents":100,"interval":1,"interval_unit":"month","require_credit_card":true}}]
            """);

        var plans = await Gateway().ListPlansAsync();

        Assert.Equal(new[] { "small", "big" }, plans.Select(p => p.Handle));
        Assert.True(plans[0].RequiresPaymentMethod);
        var request = _http.Requests.Single();
        Assert.Equal("https://test-site.chargify.com/product_families/handle:test-family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Fact]
    public async Task SendsTheSubscriptionInTheSpecifiedShape()
    {
        _http.Reply(HttpStatusCode.Created, SubscriptionJson);

        var subscription = await Gateway().CreateSubscriptionAsync(new NewSubscription(42, "gold", "r-1"));

        var request = _http.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://test-site.chargify.com/subscriptions.json", request.Url);
        Assert.Equal("""{"subscription":{"customer_id":42,"product_handle":"gold","payment_collection_method":"remittance","reference":"r-1"}}""", request.Body);
        Assert.Equal((7, "gold", "Gold", 1234L, "active"),
            (subscription.Id, subscription.PlanHandle, subscription.PlanName, subscription.PriceInCents, subscription.State));
        Assert.Equal(DateTimeOffset.Parse("2030-02-01T10:00:00-05:00"), subscription.NextBillingAt);
    }

    [Fact]
    public async Task SendsTheCustomerInTheSpecifiedShape()
    {
        _http.Reply(HttpStatusCode.Created, """{"customer":{"id":42,"reference":"eshop:a@b.c"}}""");

        var customer = await Gateway().CreateCustomerAsync(new NewBillingCustomer("eshop:a@b.c", "A", "B", "a@b.c"));

        Assert.Equal(42, customer.Id);
        Assert.Equal("""{"customer":{"first_name":"A","last_name":"B","email":"a@b.c","reference":"eshop:a@b.c"}}""",
            _http.Requests.Single().Body);
    }

    [Fact]
    public async Task ReturnsNullWhenALookupFindsNothing()
    {
        _http.Reply(HttpStatusCode.NotFound, "");

        Assert.Null(await Gateway().FindCustomerAsync("eshop:a b@c.d"));
        Assert.EndsWith("/customers/lookup.json?reference=eshop%3Aa%20b%40c.d", _http.Requests.Single().Url);
    }

    [Theory]
    [InlineData("""{"errors":["No payment method","Second"]}""", "No payment method; Second")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task SurfacesValidationErrors(string body, string expected)
    {
        _http.Reply(HttpStatusCode.UnprocessableEntity, body);

        var ex = await Assert.ThrowsAsync<BillingException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription(1, "gold", "r")));

        Assert.Equal(BillingFailure.Rejected, ex.Failure);
        Assert.EndsWith(expected, ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingFailure.NotConfigured)]
    [InlineData(HttpStatusCode.BadRequest, BillingFailure.Unexpected)]
    public async Task ClassifiesErrorStatuses(HttpStatusCode status, BillingFailure expected)
    {
        _http.Reply(status, "not json");

        var ex = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListSubscriptionsAsync(1));

        Assert.Equal(expected, ex.Failure);
    }

    [Fact]
    public async Task RetriesTransientFailuresOnReads()
    {
        _http.Reply(HttpStatusCode.ServiceUnavailable, "");
        _http.Fail(new HttpRequestException("connection reset"));
        _http.Reply(HttpStatusCode.OK, "[]");

        Assert.Empty(await Gateway().ListSubscriptionsAsync(1));
        Assert.Equal(3, _http.Requests.Count);
    }

    [Fact]
    public async Task GivesUpAfterTheRetriesAreSpent()
    {
        for (var i = 0; i < 3; i++) _http.Reply(HttpStatusCode.TooManyRequests, "");

        var ex = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListSubscriptionsAsync(1));

        Assert.Equal(BillingFailure.Unavailable, ex.Failure);
        Assert.Equal(3, _http.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesWrites()
    {
        _http.Reply(HttpStatusCode.ServiceUnavailable, "");

        await Assert.ThrowsAsync<BillingException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription(1, "gold", "r")));

        Assert.Single(_http.Requests);
    }

    [Theory]
    [InlineData(null, "test-site", "test-family")]
    [InlineData("test-key", null, "test-family")]
    [InlineData("test-key", "test-site", "")]
    [InlineData("test-key", "evil.example.com/x", "test-family")]
    public async Task SendsNothingWhenMisconfigured(string? apiKey, string? subdomain, string? family)
    {
        (_options.ApiKey, _options.Subdomain, _options.ProductFamilyHandle) = (apiKey, subdomain, family);

        var ex = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListPlansAsync());

        Assert.Equal(BillingFailure.NotConfigured, ex.Failure);
        Assert.Empty(_http.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _replies = new();

        public List<(HttpMethod Method, string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Reply(HttpStatusCode status, string body) => _replies.Enqueue(() =>
            new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        public void Fail(Exception exception) => _replies.Enqueue(() => throw exception);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            return _replies.Dequeue()();
        }
    }
}
