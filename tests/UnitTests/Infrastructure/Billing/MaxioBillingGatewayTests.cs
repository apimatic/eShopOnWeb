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
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Auth, string Body)> Requests { get; } = new();
        public Queue<(HttpStatusCode Status, string Body)> Responses { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            var (status, payload) = Responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        }
    }

    private readonly StubHandler _stub = new();

    // Builds the gateway through the real registration, with only the network replaced.
    private IBillingGateway NewGateway(Dictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "my-family"
        };
        foreach (var (key, value) in overrides ?? new()) settings[key] = value;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => _stub));

        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private const string Products = """
        [{"product":{"name":"Pro","handle":"pro","price_in_cents":29900,"interval":1,"interval_unit":"month",
          "require_credit_card":false,"archived_at":null}},
         {"product":{"name":"Old","handle":"old","price_in_cents":1,"interval":1,"interval_unit":"month",
          "archived_at":"2020-01-01T00:00:00Z"}}]
        """;

    [Fact]
    public async Task ListsUnarchivedPlansOfTheConfiguredFamily()
    {
        _stub.Responses.Enqueue((HttpStatusCode.OK, Products));

        var plan = Assert.Single(await NewGateway().ListPlansAsync(CancellationToken.None));

        Assert.Equal(("pro", 29900L), (plan.Handle, plan.PriceInCents));
        var request = Assert.Single(_stub.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:my-family/products.json?page=1&per_page=200",
            request.Uri.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), request.Auth);
    }

    [Theory]
    [InlineData("http://localhost:9999")]
    [InlineData("https://gateway.example.test/api/v1/billing")]
    [InlineData("https://gateway.example.test/api/v1/billing/")]
    public async Task UsesBaseUrlInsteadOfTheSubdomainWhenSet(string baseUrl)
    {
        _stub.Responses.Enqueue((HttpStatusCode.OK, "[]"));

        await NewGateway(new() { ["Maxio:BaseUrl"] = baseUrl }).ListPlansAsync(CancellationToken.None);

        Assert.StartsWith(baseUrl.TrimEnd('/') + "/product_families/", _stub.Requests[0].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task SendsSubscriptionsAsRemittanceInSnakeCase()
    {
        _stub.Responses.Enqueue((HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":29900,
             "currency":"USD","next_assessment_at":"2027-01-31T10:00:00+05:00",
             "product":{"name":"Pro","handle":"pro","price_in_cents":29900,"interval":1,"interval_unit":"month"},
             "customer":{"id":3,"reference":"u"}}}
            """));

        var created = await NewGateway().CreateSubscriptionAsync(3, "pro", "r", CancellationToken.None);

        Assert.Equal((7L, 3L, "pro", "USD"), (created.Id, created.CustomerId, created.PlanHandle, created.Currency));
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T10:00:00+05:00"), created.NextBillingAt);
        var sent = JsonDocument.Parse(_stub.Requests[0].Body).RootElement.GetProperty("subscription");
        Assert.Equal("pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal(3, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("remittance", sent.GetProperty("payment_collection_method").GetString());
    }

    [Fact]
    public async Task TellsDuplicateReferencesApartFromOtherRejections()
    {
        var gateway = NewGateway();
        _stub.Responses.Enqueue((HttpStatusCode.UnprocessableEntity,
            """{"errors":["Reference: must be unique - that value has been taken."]}"""));
        _stub.Responses.Enqueue((HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method"]}"""));

        await Assert.ThrowsAsync<BillingDuplicateReferenceException>(() =>
            gateway.CreateSubscriptionAsync(1, "pro", "r", CancellationToken.None));
        var rejected = await Assert.ThrowsAsync<BillingRejectedException>(() =>
            gateway.CreateSubscriptionAsync(1, "pro", "r", CancellationToken.None));
        Assert.Equal("No payment method", Assert.Single(rejected.Errors));
    }

    [Fact]
    public async Task TreatsAMissingCustomerAsNone()
    {
        _stub.Responses.Enqueue((HttpStatusCode.NotFound, ""));

        Assert.Null(await NewGateway().FindCustomerByReferenceAsync("a+b@x.com", CancellationToken.None));
        Assert.EndsWith("reference=a%2Bb%40x.com", _stub.Requests[0].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task ReportsAnUnknownProductFamilyAsMisconfiguration()
    {
        _stub.Responses.Enqueue((HttpStatusCode.NotFound, "<html></html>"));

        await Assert.ThrowsAsync<BillingConfigurationException>(() =>
            NewGateway().ListPlansAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RetriesReadsButNeverWrites()
    {
        var gateway = NewGateway();
        _stub.Responses.Enqueue((HttpStatusCode.ServiceUnavailable, ""));
        _stub.Responses.Enqueue((HttpStatusCode.OK, "[]"));

        await gateway.ListPlansAsync(CancellationToken.None);
        Assert.Equal(2, _stub.Requests.Count);

        _stub.Responses.Enqueue((HttpStatusCode.ServiceUnavailable, ""));
        var failure = await Assert.ThrowsAsync<BillingUnavailableException>(() =>
            gateway.CreateSubscriptionAsync(1, "pro", "r", CancellationToken.None));
        Assert.True(failure.OutcomeUnknown);
        Assert.Equal(3, _stub.Requests.Count);
    }

    [Fact]
    public async Task FailsClearlyWithoutCallingAnythingWhenUnconfigured()
    {
        var failure = await Assert.ThrowsAsync<BillingConfigurationException>(() =>
            NewGateway(new() { ["Maxio:ApiKey"] = "" }).ListPlansAsync(CancellationToken.None));

        Assert.Contains("Maxio:ApiKey", failure.Message);
        Assert.Empty(_stub.Requests);
    }
}
