using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string SUBSCRIPTION = """
        {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":29900,"currency":"USD",
         "next_assessment_at":"2027-02-01T02:56:42+05:00","created_at":"2027-01-01T02:56:42+05:00","cancel_at_end_of_period":null,
         "product":{"name":"Pro","handle":"pro","price_in_cents":39900,"interval":1,"interval_unit":"month"}}}
        """;

    private readonly StubHandler _maxio = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "key",
        ["Maxio:Subdomain"] = "acme",
        ["Maxio:ProductFamilyHandle"] = "family"
    };

    private IBillingGateway CreateGateway()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(_settings).Build());
        services.ConfigureAll<HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = _maxio));
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%40c.d")]
    [InlineData("", "https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%40c.d")]
    [InlineData("http://localhost:1234", "http://localhost:1234/customers/lookup.json?reference=a%2Bb%40c.d")]
    [InlineData("https://proxy.test/maxio/v1", "https://proxy.test/maxio/v1/customers/lookup.json?reference=a%2Bb%40c.d")]
    [InlineData("https://proxy.test/maxio/v1/", "https://proxy.test/maxio/v1/customers/lookup.json?reference=a%2Bb%40c.d")]
    public async Task SendsAuthenticatedRequestsToConfiguredSite(string? baseUrl, string expectedUrl)
    {
        _settings["Maxio:BaseUrl"] = baseUrl;
        _maxio.Respond(HttpStatusCode.OK, """{"customer":{"id":5}}""");

        var customerId = await CreateGateway().FindCustomerIdAsync("a+b@c.d");

        Assert.Equal(5, customerId);
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal(expectedUrl, request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("Maxio:ApiKey")]
    [InlineData("Maxio:Subdomain")]
    [InlineData("Maxio:ProductFamilyHandle")]
    public void ReportsMissingSetting(string key)
    {
        _settings.Remove(key);

        var exception = Assert.Throws<BillingConfigurationException>(CreateGateway);

        Assert.Contains(key, exception.Message);
    }

    [Fact]
    public void DoesNotNeedSubdomainWhenBaseUrlIsSet()
    {
        _settings.Remove("Maxio:Subdomain");
        _settings["Maxio:BaseUrl"] = "http://localhost:1234";

        Assert.NotNull(CreateGateway());
    }

    [Fact]
    public async Task ReadsAllPagesOfPlans()
    {
        static string Product(int i) => $$$"""{"product":{"name":"P{{{i}}}","handle":"p{{{i}}}","price_in_cents":100,"interval":1,"interval_unit":"month"}}""";
        _maxio.Respond(HttpStatusCode.OK, $"[{string.Join(",", Enumerable.Range(1, 200).Select(Product))}]");
        _maxio.Respond(HttpStatusCode.OK, $$$"""
            [{{{Product(201)}}},
             {"product":{"name":"No handle","handle":null,"price_in_cents":1}},
             {"product":{"name":"Card","handle":"card","price_in_cents":1,"interval":3,"interval_unit":"month","require_credit_card":true,"initial_charge_in_cents":500}}]
            """);
        _maxio.Respond(HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(202, plans.Count);
        Assert.All(plans, plan => Assert.Equal("EUR", plan.Currency));
        Assert.True(plans[^1].RequiresPaymentMethod);
        Assert.Equal(500, plans[^1].SetupFeeInCents);
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=2&per_page=200", _maxio.Requests[1].Url);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Respond(HttpStatusCode.OK, """[{"product":{"name":"P","handle":"p","price_in_cents":100}}]""");
        _maxio.Respond(HttpStatusCode.BadRequest, "");

        Assert.Null(Assert.Single(await CreateGateway().ListPlansAsync()).Currency);
    }

    [Fact]
    public async Task ReportsUnknownProductFamilyAsConfigurationProblem()
    {
        _maxio.Respond(HttpStatusCode.NotFound, "");

        await Assert.ThrowsAsync<BillingConfigurationException>(() => CreateGateway().ListPlansAsync());
    }

    [Fact]
    public async Task CreatesSubscriptionBilledByInvoice()
    {
        _maxio.Respond(HttpStatusCode.Created, SUBSCRIPTION);

        var subscription = await CreateGateway().CreateSubscriptionAsync(5, "pro", "r");

        Assert.Equal("""{"subscription":{"product_handle":"pro","customer_id":5,"reference":"r","payment_collection_method":"remittance"}}""",
            _maxio.Requests[0].Body);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal("USD", subscription.Currency);
        Assert.Equal(DateTimeOffset.Parse("2027-02-01T02:56:42+05:00"), subscription.NextBillingAt);
        Assert.False(subscription.CancelAtEndOfPeriod);
    }

    [Fact]
    public async Task CreatesCustomerWithReference()
    {
        _maxio.Respond(HttpStatusCode.Created, """{"customer":{"id":5}}""");

        await CreateGateway().CreateCustomerAsync("ref", new Subscriber("jane@example.com", "billing@example.com"));

        Assert.Equal("""{"customer":{"first_name":"jane","last_name":"(eShopOnWeb)","email":"billing@example.com","reference":"ref"}}""",
            _maxio.Requests[0].Body);
    }

    [Theory]
    [InlineData("""{"errors":["A: bad.","B: bad."]}""", "A: bad. B: bad.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    [InlineData("""{"errors":"nope"}""", "nope")]
    [InlineData("<html>", "The billing system rejected the request.")]
    public async Task ReportsValidationErrors(string body, string expectedMessage)
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRequestRejectedException>(() => CreateGateway().CreateSubscriptionAsync(5, "pro", "r"));

        Assert.Equal(expectedMessage, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task RetriesReads(HttpStatusCode statusCode)
    {
        _maxio.Respond(statusCode, "");
        _maxio.Respond(HttpStatusCode.OK, SUBSCRIPTION);

        Assert.NotNull(await CreateGateway().FindSubscriptionAsync("r"));
        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Fact]
    public async Task DoesNotRetryWrites()
    {
        _maxio.Respond(HttpStatusCode.BadGateway, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().CreateSubscriptionAsync(5, "pro", "r"));
        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task ReportsRejectedCredentialsAsConfigurationProblem()
    {
        _maxio.Respond(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.");

        await Assert.ThrowsAsync<BillingConfigurationException>(() => CreateGateway().FindCustomerIdAsync("r"));
    }

    [Fact]
    public async Task ReportsUnreadableBodyAsUnavailable()
    {
        _maxio.Respond(HttpStatusCode.OK, "<html>");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerIdAsync("r"));
    }

    [Theory]
    [InlineData("active", true)]
    [InlineData("on_hold", false)]
    [InlineData("canceled", false)]
    public void HasNextBillingDateOnlyWhileBillingContinues(string state, bool expected)
    {
        var subscription = new PlanSubscription { State = state, NextAssessmentAt = DateTimeOffset.UtcNow };

        Assert.Equal(expected, subscription.NextBillingAt.HasValue);
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode StatusCode, string Body)> _responses = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode statusCode, string body) => _responses.Enqueue((statusCode, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            var (statusCode, body) = _responses.Dequeue();
            return new HttpResponseMessage(statusCode) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
