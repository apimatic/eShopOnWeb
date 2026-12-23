using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private const string ApiKey = "unit-test-api-key";

    private readonly StubMaxioHandler _maxio = new();

    [Fact]
    public async Task ListPlansReadsTheConfiguredProductFamilyAndMapsProducts()
    {
        _maxio.Respond(HttpStatusCode.OK, """
            [
              {"product":{"id":7001,"name":"Pro Plan","handle":"pro","description":"Everything","price_in_cents":29900,
                          "interval":1,"interval_unit":"month","initial_charge_in_cents":null,"trial_price_in_cents":0,
                          "trial_interval":14,"trial_interval_unit":"day","archived_at":null,"require_credit_card":false,
                          "product_family":{"id":1,"handle":"family-a"}}},
              {"product":{"id":7002,"name":"Retired","handle":"retired","price_in_cents":100,"interval":1,
                          "interval_unit":"month","archived_at":"2026-01-05T10:00:00-05:00"}},
              {"product":{"id":7003,"name":"Basic Plan","handle":"basic","description":null,"price_in_cents":2900,
                          "interval":1,"interval_unit":"month","archived_at":null}}
            ]
            """);
        var gateway = CreateGateway();

        var plans = await gateway.ListPlansAsync();

        var request = Assert.Single(_maxio.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://acme.chargify.com/product_families/handle:family-a/products.json?page=1&per_page=200", request.Uri.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(ApiKey + ":x")), request.Authorization);

        // Archived products are not on sale; the rest come back cheapest first.
        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle));
        var pro = plans[1];
        Assert.Equal(7001, pro.Id);
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal("Everything", pro.Description);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
        Assert.Null(pro.InitialChargeInCents);
        Assert.Equal(14, pro.TrialInterval);
        Assert.Equal("day", pro.TrialIntervalUnit);
    }

    [Fact]
    public async Task ListPlansFollowsPagesUntilAShortPage()
    {
        var fullPage = "[" + string.Join(",", Enumerable.Range(1, 200).Select(i =>
            $$$"""{"product":{"id":{{{i}}},"name":"P{{{i}}}","handle":"p{{{i}}}","price_in_cents":{{{i}}},"interval":1,"interval_unit":"month"}}""")) + "]";
        _maxio.Respond(HttpStatusCode.OK, fullPage)
            .Respond(HttpStatusCode.OK, """[{"product":{"id":201,"name":"Last","handle":"last","price_in_cents":999999,"interval":1,"interval_unit":"month"}}]""");
        var gateway = CreateGateway();

        var plans = await gateway.ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Equal(2, _maxio.Requests.Count);
        Assert.EndsWith("products.json?page=2&per_page=200", _maxio.Requests[1].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task ListPlansReportsUnavailableWhenTheProductFamilyDoesNotExist()
    {
        _maxio.Respond(HttpStatusCode.NotFound);
        var gateway = CreateGateway();

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.ListPlansAsync());
    }

    [Fact]
    public async Task FindCustomerByReferenceReturnsTheCustomer()
    {
        _maxio.Respond(HttpStatusCode.OK, """{"customer":{"id":100443845,"reference":"demo user+1@example.com","email":"x@example.com"}}""");
        var gateway = CreateGateway();

        var customer = await gateway.FindCustomerByReferenceAsync("demo user+1@example.com");

        Assert.Equal(new BillingCustomer(100443845, "demo user+1@example.com"), customer);
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=demo%20user%2B1%40example.com", request.Uri.AbsoluteUri);
    }

    [Fact]
    public async Task FindCustomerByReferenceReturnsNullWhenMaxioHasNoSuchCustomer()
    {
        _maxio.Respond(HttpStatusCode.NotFound);
        var gateway = CreateGateway();

        Assert.Null(await gateway.FindCustomerByReferenceAsync("nobody@example.com"));
    }

    [Fact]
    public async Task CreateCustomerPostsTheDocumentedBody()
    {
        _maxio.Respond(HttpStatusCode.Created, """{"customer":{"id":55,"reference":"buyer@example.com"}}""");
        var gateway = CreateGateway();

        var customer = await gateway.CreateCustomerAsync(new NewBillingCustomer("buyer@example.com", "buyer@example.com", "buyer", "(eShopOnWeb)"));

        Assert.Equal(new BillingCustomer(55, "buyer@example.com"), customer);
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.chargify.com/customers.json", request.Uri.AbsoluteUri);
        AssertJson("""{"customer":{"first_name":"buyer","last_name":"(eShopOnWeb)","email":"buyer@example.com","reference":"buyer@example.com"}}""", request.Body);
    }

    [Fact]
    public async Task CreateSubscriptionPostsAnInvoiceBilledSignupAndMapsTheResult()
    {
        _maxio.Respond(HttpStatusCode.Created, ActiveSubscriptionJson);
        var gateway = CreateGateway();

        var subscription = await gateway.CreateSubscriptionAsync(new NewSubscription(100443845, "basic-plan", "eshop-100443845-basic-plan-1"));

        var request = Assert.Single(_maxio.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.chargify.com/subscriptions.json", request.Uri.AbsoluteUri);
        AssertJson("""{"subscription":{"product_handle":"basic-plan","customer_id":100443845,"reference":"eshop-100443845-basic-plan-1","payment_collection_method":"remittance"}}""", request.Body);

        Assert.Equal(95860415, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.False(subscription.HasEnded);
        Assert.Equal("eshop-100443845-basic-plan-1", subscription.Reference);
        Assert.Equal(100443845, subscription.CustomerId);
        Assert.Equal("basic-plan", subscription.PlanHandle);
        Assert.Equal("Basic Plan", subscription.PlanName);
        Assert.Equal(2900, subscription.PriceInCents);
        Assert.Equal("USD", subscription.Currency);
        Assert.Equal(1, subscription.Interval);
        Assert.Equal("month", subscription.IntervalUnit);
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T20:47:04+05:00"), subscription.NextBillingAt);
        Assert.Equal(DateTimeOffset.Parse("2026-12-23T20:47:04+05:00"), subscription.CurrentPeriodStartedAt);
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T20:47:04+05:00"), subscription.CurrentPeriodEndsAt);
        Assert.Null(subscription.CanceledAt);
        Assert.Equal("remittance", subscription.PaymentCollectionMethod);
    }

    [Fact]
    public async Task ListCustomerSubscriptionsMapsEverySubscriptionIncludingOnesWithoutAProduct()
    {
        _maxio.Respond(HttpStatusCode.OK, $$$"""
            [
              {{{ActiveSubscriptionJson}}},
              {"subscription":{"id":2,"state":"canceled","reference":null,"product_price_in_cents":null,"product":null,
                               "customer":{"id":100443845},"canceled_at":"2026-11-01T00:00:00Z"}}
            ]
            """);
        var gateway = CreateGateway();

        var subscriptions = await gateway.ListCustomerSubscriptionsAsync(100443845);

        Assert.Equal("https://acme.chargify.com/customers/100443845/subscriptions.json", Assert.Single(_maxio.Requests).Uri.AbsoluteUri);
        Assert.Equal(2, subscriptions.Count);
        Assert.Null(subscriptions[1].PlanHandle);
        Assert.Null(subscriptions[1].PriceInCents);
        Assert.True(subscriptions[1].HasEnded);
    }

    [Fact]
    public async Task FindSubscriptionByReferenceReturnsNullWhenMaxioHasNoSuchSubscription()
    {
        _maxio.Respond(HttpStatusCode.NotFound);
        var gateway = CreateGateway();

        Assert.Null(await gateway.FindSubscriptionByReferenceAsync("eshop-1-pro-1"));
        Assert.Equal("https://acme.chargify.com/subscriptions/lookup.json?reference=eshop-1-pro-1", Assert.Single(_maxio.Requests).Uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique - that value has been taken."]}""", "Reference: must be unique - that value has been taken.")]
    [InlineData("""{"errors":["First problem.","Second problem."]}""", "First problem. Second problem.")]
    [InlineData("""{"errors":{"customer":"Email: cannot be blank."}}""", "Email: cannot be blank.")]
    [InlineData("""not json""", "The billing provider rejected the request.")]
    public async Task UnprocessableEntityBecomesARejectionCarryingMaxiosReasons(string body, string expectedMessage)
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity, body);
        var gateway = CreateGateway();

        var rejection = await Assert.ThrowsAsync<BillingRequestRejectedException>(
            () => gateway.CreateSubscriptionAsync(new NewSubscription(1, "pro", "eshop-1-pro-1")));

        Assert.Equal(expectedMessage, rejection.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task FailedWritesAreReportedAsUnavailableAndNeverRepeated(HttpStatusCode statusCode)
    {
        _maxio.Respond(statusCode, "HTTP Basic: Access denied.");
        var gateway = CreateGateway();

        var unavailable = await Assert.ThrowsAsync<BillingUnavailableException>(
            () => gateway.CreateSubscriptionAsync(new NewSubscription(1, "pro", "eshop-1-pro-1")));

        // The outcome of a failed create is unknown, so it must not be sent twice.
        Assert.Single(_maxio.Requests);
        Assert.DoesNotContain(ApiKey, unavailable.Message);
        Assert.DoesNotContain("Access denied", unavailable.Message);
    }

    [Fact]
    public async Task NetworkFailureOnAWriteIsReportedAsUnavailableAndNeverRepeated()
    {
        _maxio.Fail(new HttpRequestException("connection reset"));
        var gateway = CreateGateway();

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => gateway.CreateCustomerAsync(new NewBillingCustomer("a@example.com", "a@example.com", "a", "b")));

        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task TransientFailureOnAReadIsRetried()
    {
        _maxio.Respond(HttpStatusCode.ServiceUnavailable)
            .Respond(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"a@example.com"}}""");
        var gateway = CreateGateway();

        var customer = await gateway.FindCustomerByReferenceAsync("a@example.com");

        Assert.Equal(7, customer!.Id);
        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Fact]
    public async Task UnreadableResponseIsReportedAsUnavailable()
    {
        _maxio.Respond(HttpStatusCode.OK, """{"customer":{"reference":"no id here"}}""");
        var gateway = CreateGateway();

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.FindCustomerByReferenceAsync("a@example.com"));
    }

    [Fact]
    public async Task BaseUrlOverrideIsUsedVerbatimInsteadOfTheSubdomain()
    {
        _maxio.Respond(HttpStatusCode.NotFound);
        var gateway = CreateGateway(new() { ["Maxio:BaseUrl"] = "http://localhost:9099/maxio-stub" });

        await gateway.FindCustomerByReferenceAsync("a@example.com");

        Assert.Equal("http://localhost:9099/maxio-stub/customers/lookup.json?reference=a%40example.com", Assert.Single(_maxio.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task EuEnvironmentUsesMaxiosEuHost()
    {
        _maxio.Respond(HttpStatusCode.NotFound);
        var gateway = CreateGateway(new() { ["Maxio:Environment"] = "EU" });

        await gateway.FindCustomerByReferenceAsync("a@example.com");

        Assert.Equal("acme.ebilling.maxio.com", Assert.Single(_maxio.Requests).Uri.Host);
    }

    [Theory]
    [InlineData("Maxio:ApiKey")]
    [InlineData("Maxio:Subdomain")]
    [InlineData("Maxio:ProductFamilyHandle")]
    public async Task MissingSettingMakesTheGatewayUnavailableWithoutCallingOut(string missingKey)
    {
        var gateway = CreateGateway(new() { [missingKey] = "" });

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.ListPlansAsync());
        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.FindCustomerByReferenceAsync("a@example.com"));

        Assert.Empty(_maxio.Requests);
    }

    private const string ActiveSubscriptionJson = """
        {"subscription":{"id":95860415,"state":"active","activated_at":"2026-12-23T20:47:05+05:00",
          "created_at":"2026-12-23T20:47:04+05:00","balance_in_cents":2900,
          "current_period_ends_at":"2027-01-23T20:47:04+05:00","next_assessment_at":"2027-01-23T20:47:04+05:00",
          "canceled_at":null,"payment_collection_method":"remittance","current_period_started_at":"2026-12-23T20:47:04+05:00",
          "product_price_in_cents":2900,"reference":"eshop-100443845-basic-plan-1","currency":"USD",
          "customer":{"id":100443845,"reference":"buyer@example.com","email":"buyer@example.com"},
          "product":{"id":7130998,"name":"Basic Plan","handle":"basic-plan","price_in_cents":3500,"interval":1,
                     "interval_unit":"month","product_family":{"handle":"family-a"}}}}
        """;

    /// <summary>
    /// Builds the gateway exactly as the application does - bound from the <c>Maxio</c> configuration
    /// section, with its resilience pipeline - but with the network replaced by the stub.
    /// </summary>
    private ISubscriptionBillingGateway CreateGateway(Dictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = ApiKey,
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "family-a"
        };
        foreach (var (key, value) in overrides ?? new())
        {
            settings[key] = value;
        }

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddLogging();
        services.AddMaxioSubscriptionBilling();
        services.Configure<HttpClientFactoryOptions>(MaxioBillingGateway.HttpClientName,
            options => options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = _maxio));

        return services.BuildServiceProvider().GetRequiredService<ISubscriptionBillingGateway>();
    }

    private static void AssertJson(string expected, string? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(
            JsonSerializer.Serialize(JsonDocument.Parse(expected).RootElement),
            JsonSerializer.Serialize(JsonDocument.Parse(actual!).RootElement));
    }
}
