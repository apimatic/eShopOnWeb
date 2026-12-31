using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string Site = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";

    private readonly StubHandler _maxio = new();

    private ISubscriptionBillingGateway CreateGateway(params (string Key, string? Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "plans"
        };
        foreach (var (key, value) in overrides) settings[key] = value;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => _maxio));

        return services.BuildServiceProvider().GetRequiredService<ISubscriptionBillingGateway>();
    }

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticatesWithTheApiKey()
    {
        _maxio.Respond(HttpStatusCode.NotFound, "");

        var customer = await CreateGateway().FindCustomerAsync("a+b@example.com", default);

        Assert.Null(customer);
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%40example.com", request.Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), request.Authorization);
    }

    [Theory]
    [InlineData("https://gateway.example.com/api/v1/billing")]
    [InlineData("https://gateway.example.com/api/v1/billing/")]
    public async Task UsesTheConfiguredBaseUrlIncludingItsPath(string baseUrl)
    {
        _maxio.Respond(HttpStatusCode.NotFound, "");

        await CreateGateway(("Maxio:BaseUrl", baseUrl), ("Maxio:Subdomain", null)).FindCustomerAsync("x", default);

        Assert.Equal("https://gateway.example.com/api/v1/billing/customers/lookup.json?reference=x",
            _maxio.Requests.Single().Uri);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesAnInvoiceBilledSubscription(bool relationshipInvoicing, string collectionMethod)
    {
        _maxio.Respond(HttpStatusCode.OK, JsonSerializer.Serialize(
            new { site = new { currency = "USD", relationship_invoicing_enabled = relationshipInvoicing } }));
        _maxio.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":5,"state":"active","product_price_in_cents":2900,"currency":"USD","reference":"r",
              "next_assessment_at":"2027-02-01T02:16:54+05:00","product":{"handle":"basic","name":"Basic","interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(7, "basic", "r", default);

        var body = _maxio.Requests.Last().Body;
        Assert.Contains($"\"customer_id\":7,\"product_handle\":\"basic\",\"reference\":\"r\",\"payment_collection_method\":\"{collectionMethod}\"", body);
        Assert.Contains("\"uniqueness_token\":", body);
        Assert.Equal("basic", subscription.PlanHandle);
        Assert.Equal(2900, subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 2, 16, 54, TimeSpan.FromHours(5)), subscription.NextBillingAt);
    }

    [Fact]
    public async Task ListsActivePlansOfTheConfiguredFamily()
    {
        _maxio.Respond(HttpStatusCode.OK, Site);
        _maxio.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},
             {"product":{"handle":"old","name":"Old","price_in_cents":100,"archived_at":"2026-01-01T00:00:00Z"}},
             {"product":{"handle":"basic","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]
            """);

        var plans = await CreateGateway().ListPlansAsync(default);

        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle));
        Assert.All(plans, p => Assert.Equal("EUR", p.Currency));
        Assert.EndsWith("/product_families/handle:plans/products.json?page=1&per_page=200", _maxio.Requests.Last().Uri);
    }

    [Fact]
    public async Task DoesNotOfferAPlanFromAnotherFamily()
    {
        _maxio.Respond(HttpStatusCode.OK,
            """{"product":{"handle":"pro","price_in_cents":1,"product_family":{"handle":"something-else"}}}""");

        Assert.Null(await CreateGateway().FindPlanAsync("pro", default));
    }

    [Theory]
    [InlineData("""{"errors":["No payment method"]}""", "No payment method")]
    [InlineData("""{"errors":"No payment method"}""", "No payment method")]
    [InlineData("""{"errors":{"customer":"No payment method"}}""", "customer: No payment method")]
    public async Task ReportsWhyAWriteWasRejected(string body, string message)
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity, body);

        var error = await Assert.ThrowsAsync<BillingRejectedException>(() => CreateGateway()
            .CreateCustomerAsync(new("r", "e@example.com", "f", "l"), default));

        Assert.Equal(message, error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingFailure.Configuration)]
    [InlineData(HttpStatusCode.TooManyRequests, BillingFailure.RateLimited)]
    public async Task ClassifiesFailuresWithoutRetrying(HttpStatusCode status, BillingFailure failure)
    {
        _maxio.Respond(status, "");

        var error = await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway().FindCustomerAsync("x", default));

        Assert.Equal(failure, error.Failure);
        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task RetriesATransientReadFailure()
    {
        _maxio.Respond(HttpStatusCode.ServiceUnavailable, "");
        _maxio.Respond(HttpStatusCode.OK, """{"customer":{"id":3,"reference":"x"}}""");

        var customer = await CreateGateway().FindCustomerAsync("x", default);

        Assert.Equal(3, customer!.Id);
        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Fact]
    public async Task NeverResendsAWrite()
    {
        _maxio.Respond(HttpStatusCode.ServiceUnavailable, "");

        var error = await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway()
            .CreateCustomerAsync(new("r", "e@example.com", "f", "l"), default));

        Assert.Equal(BillingFailure.Upstream, error.Failure);
        Assert.Single(_maxio.Requests);
    }

    [Theory]
    [InlineData("Maxio:ApiKey", null)]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:Subdomain", "evil.example.com/")]
    [InlineData("Maxio:BaseUrl", "not a url")]
    public async Task SendsNothingWhenMisconfigured(string key, string? value)
    {
        var error = await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway((key, value)).ListPlansAsync(default));

        Assert.Equal(BillingFailure.Configuration, error.Failure);
        Assert.Empty(_maxio.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Uri, string? Authorization, string Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));

            var (status, content) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        }
    }
}
