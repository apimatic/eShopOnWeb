using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

/// <summary>Checks what goes over the wire against the Maxio specification.</summary>
public class MaxioBillingGatewayTests
{
    private readonly StubHandler _maxio = new();

    private IBillingGateway Gateway(string? subdomain = "acme", string? baseUrl = null, string? apiKey = "test-key")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = apiKey,
            ["Maxio:Subdomain"] = subdomain,
            ["Maxio:BaseUrl"] = baseUrl,
            ["Maxio:ProductFamilyHandle"] = "my-family"
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptionBilling(configuration);
        services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<IBillingGateway>();
    }

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamilyWithBasicAuthentication()
    {
        _maxio.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},
             {"product":{"handle":null,"name":"No handle"}},
             {"product":{"handle":"old","name":"Old","archived_at":"2026-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await Gateway().ListPlansAsync());

        Assert.Equal(new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false), plan);
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:my-family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999")]
    [InlineData("https://proxy.example.com/maxio/")]
    public async Task UsesBaseUrlInsteadOfTheSubdomainWhenSet(string baseUrl)
    {
        _maxio.Respond(HttpStatusCode.OK, "[]");

        await Gateway(subdomain: "ignored", baseUrl: baseUrl).ListSubscriptionsAsync(5);

        Assert.Equal(baseUrl.TrimEnd('/') + "/customers/5/subscriptions.json", _maxio.Requests.Single().Url);
    }

    [Fact]
    public async Task ReturnsNullForAnUnknownCustomer()
    {
        _maxio.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await Gateway().FindCustomerAsync("a+b@example.com"));
        Assert.EndsWith("/customers/lookup.json?reference=a%2Bb%40example.com", _maxio.Requests.Single().Url);
    }

    [Fact]
    public async Task SendsTheSubscriptionPayloadAndMapsTheAnswer()
    {
        _maxio.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":11,"state":"active","reference":"r","product_price_in_cents":2900,"currency":"USD",
             "next_assessment_at":"2027-01-31T10:00:00+05:00","cancel_at_end_of_period":false,
             "product":{"handle":"basic","name":"Basic","interval":1,"interval_unit":"month","price_in_cents":3900}}}
            """);

        var subscription = await Gateway().CreateSubscriptionAsync(5, "basic", "r");

        var request = _maxio.Requests.Single();
        Assert.Equal("https://acme.chargify.com/subscriptions.json", request.Url);
        Assert.Equal("""{"subscription":{"product_handle":"basic","customer_id":5,"reference":"r","payment_collection_method":"remittance"}}""", request.Body);
        Assert.Equal(2900, subscription.PriceInCents);
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T10:00:00+05:00"), subscription.NextBillingAt);
    }

    [Fact]
    public async Task ReportsNoNextBillingDateForACancelledSubscription()
    {
        _maxio.Respond(HttpStatusCode.OK, """[{"subscription":{"id":1,"state":"canceled","next_assessment_at":"2027-01-31T10:00:00Z"}}]""");

        var subscription = Assert.Single(await Gateway().ListSubscriptionsAsync(5));

        Assert.Null(subscription.NextBillingAt);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique."]}""", "Reference: must be unique.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "can't be blank")]
    public async Task SurfacesValidationErrors(string body, string message)
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => Gateway().CreateCustomerAsync(new Subscriber("r", "e@example.com", "F", "L")));

        Assert.Equal(message, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task HidesProviderFailures(HttpStatusCode status)
    {
        _maxio.Respond(status, "secret internals");

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway().ListPlansAsync());

        Assert.DoesNotContain("secret", exception.Message);
    }

    [Fact]
    public async Task RetriesTransientFailuresOfReads()
    {
        _maxio.Respond(HttpStatusCode.TooManyRequests, "");
        _maxio.Respond(HttpStatusCode.OK, "[]");

        Assert.Empty(await Gateway().ListPlansAsync());
        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesWrites()
    {
        _maxio.Respond(HttpStatusCode.ServiceUnavailable, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway().CreateSubscriptionAsync(5, "basic", "r"));
        Assert.Single(_maxio.Requests);
    }

    [Theory]
    [InlineData(null, "acme")]
    [InlineData("test-key", null)]
    [InlineData("test-key", "evil.example.com/path#")]
    public async Task FailsClearlyWhenNotConfigured(string? apiKey, string? subdomain)
    {
        var gateway = Gateway(subdomain: subdomain, apiKey: apiKey);

        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => gateway.ListPlansAsync());
        Assert.Empty(_maxio.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
