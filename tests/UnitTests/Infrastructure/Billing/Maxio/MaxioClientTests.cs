using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioClientTests
{
    private readonly StubHttpMessageHandler _handler = new();
    private readonly MaxioOptions _options = TestOptionsMonitor.ValidOptions();

    private MaxioClient CreateClient()
    {
        return new MaxioClient(new HttpClient(_handler), new TestOptionsMonitor(_options), NullLogger<MaxioClient>.Instance);
    }

    [Fact]
    public async Task AuthenticatesWithTheApiKeyAsBasicUserNameAndPasswordX()
    {
        _handler.Respond(HttpStatusCode.OK, """{"site":{"id":1,"currency":"USD"}}""");

        await CreateClient().ReadSiteAsync();

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-api-key:x")), request.Authorization);
        Assert.Equal("application/json", request.Accept);
    }

    [Fact]
    public async Task ReadSiteGetsSiteJsonOnTheSubdomainHost()
    {
        _handler.Respond(HttpStatusCode.OK, """{"site":{"id":1,"subdomain":"acme","currency":"EUR","unknown_field":true}}""");

        var site = await CreateClient().ReadSiteAsync();

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://acme.chargify.com/site.json", request.Uri.AbsoluteUri);
        Assert.Equal("EUR", site.Site!.Currency);
    }

    [Theory]
    [InlineData("http://localhost:9090", "http://localhost:9090/site.json")]
    [InlineData("http://localhost:9090/", "http://localhost:9090/site.json")]
    [InlineData("https://gateway.example.test/maxio/v1", "https://gateway.example.test/maxio/v1/site.json")]
    public async Task BaseUrlOverrideReplacesTheDerivedHost(string baseUrl, string expected)
    {
        _options.BaseUrl = baseUrl;
        _handler.Respond(HttpStatusCode.OK, """{"site":{}}""");

        await CreateClient().ReadSiteAsync();

        Assert.Equal(expected, _handler.Requests[0].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task ListsProductsOfAFamilyAddressedByHandle()
    {
        _handler.Respond(HttpStatusCode.OK, """
            [{"product":{"id":7,"name":"Pro Plan","handle":"eshop-pro","description":"","price_in_cents":29900,
              "interval":1,"interval_unit":"month","initial_charge_in_cents":null,"trial_price_in_cents":null,
              "trial_interval":null,"trial_interval_unit":null,"archived_at":null,"require_credit_card":false,
              "expiration_interval_unit":null,"product_family":{"id":3,"name":"Family","handle":"plans"}}}]
            """);

        var products = await CreateClient().ListProductsForProductFamilyAsync(MaxioClient.HandlePrefix + "eshop subscribe", 2, 200);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://acme.chargify.com/product_families/handle:eshop%20subscribe/products.json?page=2&per_page=200", request.Uri.AbsoluteUri);
        var product = Assert.Single(products).Product!;
        Assert.Equal(7, product.Id);
        Assert.Equal("eshop-pro", product.Handle);
        Assert.Equal(29900, product.PriceInCents);
        Assert.Equal("month", product.IntervalUnit);
        Assert.False(product.RequireCreditCard);
        Assert.Equal("plans", product.ProductFamily!.Handle);
    }

    [Fact]
    public async Task LooksUpACustomerByReference()
    {
        _handler.Respond(HttpStatusCode.OK, """{"customer":{"id":42,"first_name":"A","last_name":"B","email":"a@b.c","reference":"eshop:a@b.c"}}""");

        var response = await CreateClient().ReadCustomerByReferenceAsync("eshop:a+tag@b.c");

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshop%3Aa%2Btag%40b.c", request.Uri.AbsoluteUri);
        Assert.Equal(42, response!.Customer!.Id);
    }

    [Fact]
    public async Task LookupsReturnNullWhenNothingHasTheReference()
    {
        _handler.Respond(HttpStatusCode.NotFound).Respond(HttpStatusCode.NotFound);
        var client = CreateClient();

        Assert.Null(await client.ReadCustomerByReferenceAsync("missing"));
        Assert.Null(await client.FindSubscriptionAsync("missing"));
        Assert.Equal("https://acme.chargify.com/subscriptions/lookup.json?reference=missing", _handler.Requests[1].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task CreatesACustomerWithTheDocumentedRequestBody()
    {
        _handler.Respond(HttpStatusCode.Created, """{"customer":{"id":42,"reference":"eshop:a@b.c","email":"a@b.c"}}""");

        var response = await CreateClient().CreateCustomerAsync(new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer { FirstName = "A", LastName = "B", Email = "a@b.c", Reference = "eshop:a@b.c" }
        });

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.chargify.com/customers.json", request.Uri.AbsoluteUri);
        Assert.Equal("application/json", request.ContentType);
        AssertJsonEqual("""{"customer":{"first_name":"A","last_name":"B","email":"a@b.c","reference":"eshop:a@b.c"}}""", request.Body!);
        Assert.Equal(42, response.Customer!.Id);
    }

    [Fact]
    public async Task CreatesASubscriptionWithTheDocumentedRequestBody()
    {
        _handler.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":99,"state":"active","product_price_in_cents":29900,"currency":"USD",
              "current_period_started_at":"2026-12-23T20:47:35+05:00","current_period_ends_at":"2027-01-23T20:47:35+05:00",
              "next_assessment_at":"2027-01-23T20:47:35+05:00","activated_at":"2026-12-23T20:47:37+05:00",
              "created_at":"2026-12-23T20:47:35+05:00","canceled_at":null,"reference":"ref-1",
              "customer":{"id":42,"reference":"eshop:a@b.c"},
              "product":{"id":7,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
            """);

        var response = await CreateClient().CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = "eshop-pro",
                CustomerId = 42,
                Reference = "ref-1",
                PaymentCollectionMethod = "remittance"
            }
        });

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.chargify.com/subscriptions.json", request.Uri.AbsoluteUri);
        AssertJsonEqual("""{"subscription":{"product_handle":"eshop-pro","customer_id":42,"reference":"ref-1","payment_collection_method":"remittance"}}""", request.Body!);

        var subscription = response.Subscription!;
        Assert.Equal(99, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal(29900, subscription.ProductPriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 20, 47, 35, TimeSpan.FromHours(5)), subscription.NextAssessmentAt);
        Assert.Null(subscription.CanceledAt);
        Assert.Equal("eshop-pro", subscription.Product!.Handle);
        Assert.Equal(42, subscription.Customer!.Id);
    }

    [Fact]
    public async Task ListsTheSubscriptionsOfACustomer()
    {
        _handler.Respond(HttpStatusCode.OK, """[{"subscription":{"id":1,"state":"canceled","product":null}},{"subscription":{"id":2,"state":"active"}}]""");

        var subscriptions = await CreateClient().ListCustomerSubscriptionsAsync(42);

        Assert.Equal("https://acme.chargify.com/customers/42/subscriptions.json", _handler.Requests[0].Uri.AbsoluteUri);
        Assert.Equal(new long[] { 1, 2 }, subscriptions.Select(s => s.Subscription!.Id));
        Assert.Null(subscriptions[0].Subscription!.Product);
    }

    [Fact]
    public async Task NonSuccessBecomesMaxioApiExceptionWithTheParsedErrors()
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");

        var ex = await Assert.ThrowsAsync<MaxioApiException>(() => CreateClient().CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest()));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, ex.StatusCode);
        Assert.Equal("createSubscription", ex.OperationId);
        Assert.Equal(new[] { "Reference: must be unique - that value has been taken." }, ex.Errors);
    }

    [Fact]
    public async Task NotFoundIsAnErrorForOperationsThatAreNotLookups()
    {
        _handler.Respond(HttpStatusCode.NotFound);

        var ex = await Assert.ThrowsAsync<MaxioApiException>(() => CreateClient().ListCustomerSubscriptionsAsync(1));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task NetworkFailuresAndUnreadableBodiesBecomeTransportExceptions()
    {
        _handler.Throw(new HttpRequestException("connection refused"))
            .Throw(new TimeoutException())
            .Respond(HttpStatusCode.OK, "<html>maintenance</html>")
            .Respond(HttpStatusCode.OK, "null");
        var client = CreateClient();

        await Assert.ThrowsAsync<MaxioTransportException>(() => client.ReadSiteAsync());
        await Assert.ThrowsAsync<MaxioTransportException>(() => client.ReadSiteAsync());
        await Assert.ThrowsAsync<MaxioTransportException>(() => client.ReadSiteAsync());
        await Assert.ThrowsAsync<MaxioTransportException>(() => client.ReadSiteAsync());
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsAnOutage()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        _handler.Throw(new OperationCanceledException(cancellation.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateClient().ReadSiteAsync(cancellation.Token));
    }

    [Fact]
    public async Task DoesNotCallMaxioWhileNotConfigured()
    {
        _options.ApiKey = null;

        await Assert.ThrowsAsync<OptionsValidationException>(() => CreateClient().ReadSiteAsync());

        Assert.Empty(_handler.Requests);
    }

    private static void AssertJsonEqual(string expected, string actual)
    {
        Assert.Equal(JsonSerializer.Serialize(JsonDocument.Parse(expected).RootElement), JsonSerializer.Serialize(JsonDocument.Parse(actual).RootElement));
    }
}
