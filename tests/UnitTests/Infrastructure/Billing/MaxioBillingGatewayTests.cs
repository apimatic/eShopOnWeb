using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string ProductJson = """
        {"product":{"id":1,"handle":"pro","name":"Pro Plan","description":null,"price_in_cents":29900,"interval":1,
        "interval_unit":"month","require_credit_card":false,"initial_charge_in_cents":null,"trial_interval":null,"archived_at":null}}
        """;
    private const string SubscriptionJson = """
        {"subscription":{"id":7,"state":"active","product_price_in_cents":29900,"currency":"USD","cancel_at_end_of_period":false,
        "next_assessment_at":"2027-01-23T15:04:30+05:00","current_period_ends_at":"2027-01-23T15:04:30+05:00",
        "product":{"handle":"pro","name":"Pro Plan","price_in_cents":39900,"interval":1,"interval_unit":"month"}}}
        """;

    private readonly StubHandler _maxio = new();

    [Fact]
    public async Task ListsPlansOfConfiguredFamily()
    {
        _maxio.Respond("/product_families/handle:my-family/products.json", $"[{ProductJson}]");
        _maxio.Respond("/site.json", """{"site":{"currency":"EUR"}}""");

        var plan = Assert.Single(await CreateGateway().ListPlansAsync());

        Assert.Equal(("pro", "Pro Plan", 299m, "EUR", 1, "month"),
            (plan.Handle, plan.Name, plan.Price, plan.Currency, plan.Interval, plan.IntervalUnit));
        Assert.Equal("https", _maxio.Requests[0].Uri.Scheme);
        Assert.Equal("my-site.chargify.com", _maxio.Requests[0].Uri.Host);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), _maxio.Requests[0].Authorization);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Respond("/product_families/handle:my-family/products.json", $"[{ProductJson}]");

        Assert.Null(Assert.Single(await CreateGateway().ListPlansAsync()).Currency);
    }

    [Theory]
    [InlineData("http://localhost:9999/maxio/v1")]
    [InlineData("http://localhost:9999/maxio/v1/")]
    public async Task PrefersBaseUrlIncludingItsPath(string baseUrl)
    {
        _maxio.Respond("/maxio/v1/customers/lookup.json", """{"customer":{"id":5}}""");

        Assert.Equal(5, await CreateGateway(baseUrl).FindCustomerIdAsync("a+b@example.com"));
        Assert.Equal("http://localhost:9999/maxio/v1/customers/lookup.json?reference=a%2Bb%40example.com",
            Assert.Single(_maxio.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task ReturnsNullForUnknownCustomer()
    {
        Assert.Null(await CreateGateway().FindCustomerIdAsync("unknown"));
    }

    [Fact]
    public async Task ReadsAllPagesOfSubscriptions()
    {
        _maxio.Respond(r => r.Uri.Query.Contains("page=1&"), $"[{string.Join(",", Enumerable.Repeat(SubscriptionJson, 200))}]");
        _maxio.Respond(r => r.Uri.Query.Contains("page=2&"), $"[{SubscriptionJson}]");

        Assert.Equal(201, (await CreateGateway().ListSubscriptionsAsync(5)).Count);
    }

    [Fact]
    public async Task CreatesInvoicedSubscription()
    {
        _maxio.Respond("/subscriptions.json", SubscriptionJson, HttpStatusCode.Created);

        var subscription = await CreateGateway().CreateSubscriptionAsync(5, "pro", "ref");

        Assert.Equal(
            """{"subscription":{"product_handle":"pro","customer_id":5,"payment_collection_method":"remittance","reference":"ref"}}""",
            Assert.Single(_maxio.Requests).Body);
        Assert.Equal(299m, subscription.Price);
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 10, 4, 30, TimeSpan.Zero), subscription.NextBillingDate);
    }

    [Fact]
    public async Task CreatesCustomerWithRequiredNames()
    {
        _maxio.Respond("/customers.json", """{"customer":{"id":5}}""", HttpStatusCode.Created);
        var subscriber = new Subscriber("jane", "jane@example.com");

        Assert.Equal(5, await CreateGateway().CreateCustomerAsync(subscriber));
        Assert.Equal(
            $$$"""{"customer":{"first_name":"jane","last_name":"eShopOnWeb","email":"jane@example.com","reference":"{{{subscriber.BillingReference}}}"}}""",
            Assert.Single(_maxio.Requests).Body);
    }

    [Theory]
    [InlineData("""{"errors":["First.","Second."]}""", "First. Second.")]
    [InlineData("""{"errors":{"customer":"is invalid"}}""", "customer: is invalid")]
    [InlineData("<html>", "The billing system rejected the request.")]
    public async Task ReportsValidationErrors(string body, string message)
    {
        _maxio.Respond("/subscriptions.json", body, HttpStatusCode.UnprocessableEntity);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => CreateGateway().CreateSubscriptionAsync(5, "pro", "ref"));

        Assert.Equal(message, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(BillingConfigurationException), 1)]
    [InlineData(HttpStatusCode.UnprocessableEntity, typeof(BillingConfigurationException), 1)]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(BillingUnavailableException), 1)]
    [InlineData(HttpStatusCode.BadGateway, typeof(BillingUnavailableException), 3)]
    public async Task TranslatesFailedReads(HttpStatusCode statusCode, Type exceptionType, int requests)
    {
        _maxio.Respond("/customers/lookup.json", "", statusCode);

        await Assert.ThrowsAsync(exceptionType, () => CreateGateway().FindCustomerIdAsync("ref"));
        Assert.Equal(requests, _maxio.Requests.Count);
    }

    [Fact]
    public async Task DoesNotRetryWrites()
    {
        _maxio.Respond("/subscriptions.json", "", HttpStatusCode.BadGateway);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().CreateSubscriptionAsync(5, "pro", "ref"));
        Assert.Single(_maxio.Requests);
    }

    [Theory]
    [InlineData(null, "site", "family", null, "ApiKey")]
    [InlineData("key", null, "family", null, "Subdomain")]
    [InlineData("key", "evil.example/", "family", null, "Subdomain")]
    [InlineData("key", "site", null, null, "ProductFamilyHandle")]
    [InlineData("key", null, "family", "not a url", "BaseUrl")]
    [InlineData("key", null, "family", "http://localhost:1", null)]
    [InlineData("key", "site", "family", null, null)]
    public void ValidatesOptions(string? apiKey, string? subdomain, string? family, string? baseUrl, string? invalidKey)
    {
        var result = new MaxioOptionsValidator().Validate(null, new MaxioOptions
        {
            ApiKey = apiKey, Subdomain = subdomain, ProductFamilyHandle = family, BaseUrl = baseUrl
        });

        Assert.Equal(invalidKey is null, result.Succeeded);
        if (invalidKey is not null) Assert.Contains($"Maxio:{invalidKey}", result.FailureMessage);
    }

    private IBillingGateway CreateGateway(string? baseUrl = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "my-site",
            ["Maxio:ProductFamilyHandle"] = "my-family",
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSubscriptionBilling(configuration);
        services.ConfigureAll<HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _maxio));
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private record SentRequest(Uri Uri, string? Authorization, string? Body);

    private class StubHandler : HttpMessageHandler
    {
        private readonly List<(Func<SentRequest, bool> Matches, string Body, HttpStatusCode StatusCode)> _responses = new();

        public List<SentRequest> Requests { get; } = new();

        public void Respond(string path, string body, HttpStatusCode statusCode = HttpStatusCode.OK)
            => Respond(r => r.Uri.AbsolutePath == path, body, statusCode);

        public void Respond(Func<SentRequest, bool> matches, string body, HttpStatusCode statusCode = HttpStatusCode.OK)
            => _responses.Add((matches, body, statusCode));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sent = new SentRequest(request.RequestUri!, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Add(sent);

            var match = _responses.FirstOrDefault(r => r.Matches(sent));
            return new HttpResponseMessage(match.Matches is null ? HttpStatusCode.NotFound : match.StatusCode)
            {
                RequestMessage = request,
                Content = new StringContent(match.Body ?? "", Encoding.UTF8, "application/json")
            };
        }
    }
}
