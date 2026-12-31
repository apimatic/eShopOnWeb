using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _maxio = new();

    /// <summary>Builds the gateway through the real registration, with only the network replaced.</summary>
    private IBillingGateway Gateway(string? apiKey = "test-key", string? subdomain = "acme", string? baseUrl = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = apiKey,
                ["Maxio:Subdomain"] = subdomain,
                ["Maxio:ProductFamilyHandle"] = "my-family",
                ["Maxio:BaseUrl"] = baseUrl
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(configuration);
        services.ConfigureAll<HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = _maxio));

        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticatesWithTheApiKey()
    {
        _maxio.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:my-family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999/mock/api")]
    [InlineData("http://localhost:9999/mock/api/")]
    public async Task UsesBaseUrlVerbatimWhenSet(string baseUrl)
    {
        _maxio.Respond(HttpStatusCode.OK, "[]");

        await Gateway(subdomain: null, baseUrl: baseUrl).ListPlansAsync();

        Assert.StartsWith("http://localhost:9999/mock/api/product_families/", Assert.Single(_maxio.Requests).Url);
    }

    [Fact]
    public async Task MapsPlansAndSkipsArchivedOnes()
    {
        _maxio.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","description":"","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month","archived_at":"2026-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await Gateway().ListPlansAsync());

        Assert.Equal(new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false), plan);
    }

    [Fact]
    public async Task SendsACardlessSubscriptionWithReferenceAndUniquenessToken()
    {
        _maxio.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","reference":"ref-1","product_price_in_cents":29900,"currency":"USD",
             "next_assessment_at":"2027-01-31T10:00:00+05:00","payment_collection_method":"remittance",
             "product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await Gateway().CreateSubscriptionAsync(42, "pro", "ref-1");

        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://acme.chargify.com/subscriptions.json", request.Url);
        using var body = JsonDocument.Parse(request.Body!);
        var sent = body.RootElement.GetProperty("subscription");
        Assert.Equal("pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal(42, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("ref-1", sent.GetProperty("reference").GetString());
        Assert.Equal("remittance", sent.GetProperty("payment_collection_method").GetString());
        Assert.True(Guid.TryParse(body.RootElement.GetProperty("uniqueness_token").GetString(), out _));

        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T10:00:00+05:00"), subscription.NextBillingAt);
    }

    [Fact]
    public async Task ReturnsNullForAnUnknownCustomer()
    {
        _maxio.Respond(HttpStatusCode.NotFound, "");

        var customer = await Gateway().FindCustomerByReferenceAsync("eshoponweb:a+b@example.com");

        Assert.Null(customer);
        Assert.EndsWith("customers/lookup.json?reference=eshoponweb%3Aa%2Bb%40example.com", Assert.Single(_maxio.Requests).Url);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique - that value has been taken."]}""", "Reference: must be unique - that value has been taken.")]
    [InlineData("""{"errors":{"customer":"is invalid"}}""", "customer: is invalid")]
    public async Task ReportsValidationErrors(string body, string expected)
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => Gateway().CreateSubscriptionAsync(1, "pro", "r"));

        Assert.Equal(expected, exception.Message);
    }

    [Fact]
    public async Task ReportsADuplicateSubmissionAsInProgress()
    {
        _maxio.Respond(HttpStatusCode.Conflict, """{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""");

        await Assert.ThrowsAsync<SubscriptionInProgressException>(() => Gateway().CreateSubscriptionAsync(1, "pro", "r"));
    }

    [Fact]
    public async Task DoesNotRetryWhenRateLimited()
    {
        _maxio.Respond(HttpStatusCode.TooManyRequests, "");

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway().ListPlansAsync());

        Assert.True(exception.RateLimited);
        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task RetriesAFailedRead()
    {
        _maxio.Respond(HttpStatusCode.InternalServerError, "");
        _maxio.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesAWrite()
    {
        _maxio.Respond(HttpStatusCode.InternalServerError, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway().CreateSubscriptionAsync(1, "pro", "r"));

        Assert.Single(_maxio.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ReportsRejectedCredentialsAsAConfigurationProblem(HttpStatusCode status)
    {
        _maxio.Respond(status, "");

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().ListPlansAsync());
    }

    [Fact]
    public async Task ReportsMissingSettingsWithoutCallingMaxio()
    {
        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway(apiKey: null).ListPlansAsync());

        Assert.Empty(_maxio.Requests);
    }

    private record SentRequest(string Url, string? Authorization, string? Body);

    /// <summary>Answers with the queued responses in order; the last one repeats.</summary>
    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<SentRequest> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new SentRequest(
                request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            var (status, body) = _responses.Count > 1 ? _responses.Dequeue() : _responses.Peek();

            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }
    }
}
