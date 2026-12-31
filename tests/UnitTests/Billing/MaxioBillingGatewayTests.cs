using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class MaxioBillingGatewayTests
{
    private const string SubscriptionJson = """
        {"subscription":{"id":42,"state":"active","reference":"a@b.com:pro","product_price_in_cents":29900,
         "currency":"USD","payment_collection_method":"remittance","next_assessment_at":"2027-01-31T17:17:08+05:00",
         "cancel_at_end_of_period":null,"product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
        """;

    private readonly StubHttpMessageHandler _http = new();

    private MaxioBillingGateway NewGateway(Action<MaxioSettings>? configure = null)
    {
        var settings = new MaxioSettings { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "family" };
        configure?.Invoke(settings);
        var retry = new MaxioRetryHandler(TimeSpan.Zero) { InnerHandler = _http };

        return new MaxioBillingGateway(new HttpClient(retry), Options.Create(settings),
            NullLogger<MaxioBillingGateway>.Instance);
    }

    [Theory]
    [InlineData(null, null, "https://acme.chargify.com/")]
    [InlineData("US", null, "https://acme.chargify.com/")]
    [InlineData("EU", null, "https://acme.ebilling.maxio.com/")]
    [InlineData("EU", "http://localhost:9999/maxio", "http://localhost:9999/maxio/")]
    public async Task BuildsTheBaseAddressFromSettings(string? environment, string? baseUrl, string expected)
    {
        _http.Returns("[]");

        await NewGateway(s => { s.Environment = environment; s.BaseUrl = baseUrl; }).ListPlansAsync(default);

        Assert.Equal(expected + "product_families/handle:family/products.json?page=1&per_page=200&include_archived=false",
            Assert.Single(_http.Requests).Url);
    }

    [Fact]
    public async Task AuthenticatesWithTheApiKeyAsBasicUserName()
    {
        _http.Returns("[]");

        await NewGateway().ListPlansAsync(default);

        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x"));
        Assert.Equal(expected, Assert.Single(_http.Requests).Authorization);
    }

    [Fact]
    public async Task ReadsPlansAndSkipsArchivedOnes()
    {
        _http.Returns("""
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},
             {"product":{"handle":"old","name":"Old","archived_at":"2026-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await NewGateway().ListPlansAsync(default));

        Assert.Equal(("pro", 29900L, 1, "month"), (plan.Handle, plan.PriceInCents, plan.Interval, plan.IntervalUnit));
    }

    [Fact]
    public async Task ReturnsNoCustomerWhenLookupIsNotFound()
    {
        _http.Returns("", HttpStatusCode.NotFound);

        Assert.Null(await NewGateway().FindCustomerIdAsync("a+b@c.com", default));
        Assert.EndsWith("/customers/lookup.json?reference=a%2Bb%40c.com", Assert.Single(_http.Requests).Url);
    }

    [Fact]
    public async Task CreatesCustomerWithTheSpecifiedShape()
    {
        _http.Returns("""{"customer":{"id":7}}""", HttpStatusCode.Created);

        var id = await NewGateway().CreateCustomerAsync(new Subscriber("jane.doe@b.com", "jane.doe@b.com"), default);

        Assert.Equal(7, id);
        var request = Assert.Single(_http.Requests);
        Assert.Equal((HttpMethod.Post, "https://acme.chargify.com/customers.json"), (request.Method, request.Url));
        Assert.Equal("""{"customer":{"first_name":"jane","last_name":"doe","email":"jane.doe@b.com","reference":"jane.doe@b.com"}}""",
            request.Body);
    }

    [Fact]
    public async Task CreatesInvoicedSubscriptionAndMapsTheResponse()
    {
        _http.Returns(SubscriptionJson, HttpStatusCode.Created);

        var subscription = await NewGateway().CreateSubscriptionAsync(7, "pro", "a@b.com:pro", default);

        Assert.Equal("""{"subscription":{"product_handle":"pro","customer_id":7,"reference":"a@b.com:pro","payment_collection_method":"remittance"}}""",
            Assert.Single(_http.Requests).Body);
        Assert.Equal((42, "active", "pro", 29900L, "USD"),
            (subscription.Id, subscription.State, subscription.PlanHandle, subscription.PriceInCents, subscription.Currency));
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T17:17:08+05:00"), subscription.NextBillingDate);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique."]}""", "Reference: must be unique.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReportsValidationErrors(string body, string expected)
    {
        _http.Returns(body, HttpStatusCode.UnprocessableEntity);

        var error = await Assert.ThrowsAsync<BillingRejectedException>(
            () => NewGateway().CreateSubscriptionAsync(7, "pro", "ref", default));

        Assert.Equal(expected, error.Message);
    }

    [Fact]
    public async Task TreatsRefusedCredentialsAsMisconfiguration()
    {
        _http.Returns("", HttpStatusCode.Unauthorized);

        await Assert.ThrowsAsync<BillingConfigurationException>(() => NewGateway().ListPlansAsync(default));
    }

    [Fact]
    public async Task RetriesReadsOnServerErrors()
    {
        _http.Returns("", HttpStatusCode.ServiceUnavailable).Returns("[]");

        Assert.Empty(await NewGateway().ListPlansAsync(default));
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task DoesNotRetryWritesOnServerErrors()
    {
        _http.Returns("", HttpStatusCode.InternalServerError);

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => NewGateway().CreateSubscriptionAsync(7, "pro", "ref", default));
        Assert.Single(_http.Requests);
    }

    [Theory]
    [InlineData(null, "acme", "family")]
    [InlineData("key", null, "family")]
    [InlineData("key", "acme", null)]
    [InlineData("key", "evil.example.com/path", "family")]
    public async Task SendsNothingWhenSettingsAreUnusable(string? apiKey, string? subdomain, string? family)
    {
        var gateway = NewGateway(s => { s.ApiKey = apiKey; s.Subdomain = subdomain; s.ProductFamilyHandle = family; });

        await Assert.ThrowsAsync<BillingConfigurationException>(() => gateway.ListPlansAsync(default));
        Assert.Empty(_http.Requests);
    }
}
