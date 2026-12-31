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
    private readonly StubHandler _handler = new();

    private IBillingGateway CreateGateway(params (string Key, string Value)[] overrides)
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
        services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _handler);
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticatesWithTheApiKey()
    {
        _handler.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway().ListPlansAsync();

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), request.Authorization);
    }

    [Theory]
    [InlineData("https://billing.example.test/api/v1/billing")]
    [InlineData("https://billing.example.test/api/v1/billing/")]
    public async Task UsesTheBaseUrlOverrideIncludingItsPath(string baseUrl)
    {
        _handler.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway(("Maxio:BaseUrl", baseUrl)).ListPlansAsync();

        Assert.StartsWith("https://billing.example.test/api/v1/billing/product_families/", _handler.Requests[0].Url);
    }

    [Fact]
    public async Task SendsRemittanceAndTheUniquenessTokenWhenCreatingASubscription()
    {
        _handler.Respond(HttpStatusCode.OK, """{"site":{"relationship_invoicing_enabled":true}}""");
        _handler.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":5,"state":"active","product_price_in_cents":29900,"currency":"USD",
             "next_assessment_at":"2030-02-01T00:00:00+05:00","product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(42, "pro", "key-1");

        using var body = JsonDocument.Parse(_handler.Requests[1].Body!);
        Assert.Equal("key-1", body.RootElement.GetProperty("uniqueness_token").GetString());
        var sent = body.RootElement.GetProperty("subscription");
        Assert.Equal("pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal(42, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("remittance", sent.GetProperty("payment_collection_method").GetString());

        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.FromHours(5)), subscription.NextBillingDate);
    }

    [Fact]
    public async Task ReturnsNoCustomerWhenLookupIsNotFound()
    {
        _handler.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerAsync("a+b@example.com"));
        Assert.EndsWith("customers/lookup.json?reference=a%2Bb%40example.com", _handler.Requests[0].Url);
    }

    [Theory]
    [InlineData("""{"errors":["Too short.","Too long."]}""", "Too short. Too long.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task SurfacesValidationMessages(string body, string expected)
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, body);

        var ex = await Assert.ThrowsAsync<BillingRejectedException>(
            () => CreateGateway().CreateCustomerAsync("ref", new("u", "u@example.com", "U", "T")));

        Assert.Equal(expected, ex.Message);
    }

    [Fact]
    public async Task MarksAFailedWriteAsUnknownAndDoesNotRetryIt()
    {
        _handler.Respond(HttpStatusCode.BadGateway, "");

        var ex = await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway().CreateCustomerAsync("ref", new("u", "u@example.com", "U", "T")));

        Assert.True(ex.OutcomeUnknown);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task RetriesATransientReadFailure()
    {
        _handler.Respond(HttpStatusCode.ServiceUnavailable, "");
        _handler.Respond(HttpStatusCode.OK, "[]");

        Assert.Empty(await CreateGateway().ListSubscriptionsAsync(1));
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task RefusesToCallOutWhenNotConfigured()
    {
        await Assert.ThrowsAsync<BillingNotConfiguredException>(
            () => CreateGateway(("Maxio:ApiKey", "")).ListPlansAsync());

        Assert.Empty(_handler.Requests);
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
