using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _handler = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "acme",
        ["Maxio:ProductFamilyHandle"] = "plans"
    };

    // Resolved through the real registration, so that binding, validation and the HTTP pipeline are covered too
    private IBillingGateway CreateGateway()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(_settings).Build());
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => _handler));
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    [Fact]
    public async Task SendsApiKeyAsBasicAuthToSiteDerivedFromSubdomain()
    {
        _handler.Respond = _ => (HttpStatusCode.OK, """{"customer":{"id":7}}""");

        var customer = await CreateGateway().FindCustomerAsync("a+b&c");

        Assert.Equal(7, customer!.Id);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%26c", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999/maxio")]
    [InlineData("http://localhost:9999/maxio/")]
    public async Task UsesBaseUrlInsteadOfSubdomainWhenSet(string baseUrl)
    {
        _settings["Maxio:BaseUrl"] = baseUrl;
        _settings["Maxio:Subdomain"] = null;
        _handler.Respond = _ => (HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerAsync("x"));

        Assert.Equal("http://localhost:9999/maxio/customers/lookup.json?reference=x", Assert.Single(_handler.Requests).Url);
    }

    [Theory]
    [InlineData("Maxio:ApiKey", "")]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:Subdomain", "")]
    [InlineData("Maxio:Subdomain", "evil.example/")]
    [InlineData("Maxio:BaseUrl", "not a url")]
    public async Task ReportsUnavailableWithoutSendingWhenMisconfigured(string key, string value)
    {
        _settings[key] = value;

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().ListPlansAsync());

        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ListsPlansOfConfiguredFamily()
    {
        _handler.Respond = r => r.Url.Contains("/site.json")
            ? (HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""")
            : (HttpStatusCode.OK, """
                [{"product":{"name":"Pro","handle":"pro","price_in_cents":29950,"interval":1,"interval_unit":"month","require_credit_card":true,"initial_charge_in_cents":500}},
                 {"product":{"name":"Basic","handle":"basic","description":"","price_in_cents":2900,"interval":3,"interval_unit":"month","archived_at":null}},
                 {"product":{"name":"No handle","handle":null,"price_in_cents":1}},
                 {"product":{"name":"Old","handle":"old","price_in_cents":1,"archived_at":"2020-01-01T00:00:00Z"}}]
                """);

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Contains(_handler.Requests, r => r.Url == "https://acme.chargify.com/product_families/handle%3Aplans/products.json?page=1&per_page=200");
        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle));
        Assert.Equal(
            new SubscriptionPlan
            {
                Handle = "pro", Name = "Pro", Price = 299.50m, Currency = "EUR", Interval = 1, IntervalUnit = "month",
                SetupFee = 5m, RequiresPaymentMethod = true
            },
            plans[1]);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _handler.Respond = r => r.Url.Contains("/site.json")
            ? (HttpStatusCode.Forbidden, "")
            : (HttpStatusCode.OK, """[{"product":{"name":"Pro","handle":"pro","price_in_cents":100}}]""");

        Assert.Null(Assert.Single(await CreateGateway().ListPlansAsync()).Currency);
    }

    [Fact]
    public async Task ReadsAllPagesOfSubscriptions()
    {
        _handler.Respond = r =>
        {
            var count = r.Url.Contains("page=1&") ? 200 : 1;
            var items = Enumerable.Repeat("""{"subscription":{"id":1,"state":"active","product":null}}""", count);
            return (HttpStatusCode.OK, $"[{string.Join(",", items)}]");
        };

        var subscriptions = await CreateGateway().ListSubscriptionsAsync(42);

        Assert.Equal(201, subscriptions.Count);
        Assert.All(_handler.Requests, r => Assert.Contains("/subscriptions.json?customer_id=42&page=", r.Url));
    }

    [Fact]
    public async Task CreatesInvoicedSubscriptionAndMapsResponse()
    {
        _handler.Respond = _ => (HttpStatusCode.Created, """
            {"subscription":{"id":5,"state":"active","reference":"ref","product_price_in_cents":29900,"currency":"USD",
             "next_assessment_at":"2027-01-23T15:03:53+05:00","current_period_ends_at":"2027-01-23T15:03:53+05:00","cancel_at_end_of_period":null,
             "product":{"handle":"pro","name":"Pro","price_in_cents":39900,"interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(new NewSubscription("ref", 42, "pro"));

        using var body = JsonDocument.Parse(Assert.Single(_handler.Requests).Body!);
        Assert.Equal(
            """{"product_handle":"pro","customer_id":42,"reference":"ref","payment_collection_method":"remittance"}""",
            body.RootElement.GetProperty("subscription").GetRawText());
        Assert.Equal("pro", subscription.PlanHandle);
        Assert.Equal(299m, subscription.Price); // What the shopper pays, not the plan's current price
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T10:03:53Z"), subscription.NextBillingDate);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique - that value has been taken."]}""", "Reference: must be unique - that value has been taken.", true)]
    [InlineData("""{"errors":{"customer":"is invalid"}}""", "customer: is invalid", false)]
    [InlineData("<html>", "The billing system rejected the request.", false)]
    public async Task ReportsRejection(string body, string expectedMessage, bool expectedConflict)
    {
        _handler.Respond = _ => (HttpStatusCode.UnprocessableEntity, body);

        var ex = await Assert.ThrowsAsync<BillingRequestRejectedException>(
            () => CreateGateway().CreateCustomerAsync(new NewBillingCustomer("ref", "a", "b", "a@example.com")));

        Assert.Equal(expectedMessage, ex.Message);
        Assert.Equal(expectedConflict, ex.IsReferenceConflict);
        Assert.Single(_handler.Requests); // Not retried
    }

    [Fact]
    public async Task RetriesTransientFailures()
    {
        _handler.Respond = _ => _handler.Requests.Count == 1
            ? (HttpStatusCode.ServiceUnavailable, "")
            : (HttpStatusCode.Created, """{"customer":{"id":7}}""");

        var customer = await CreateGateway().CreateCustomerAsync(new NewBillingCustomer("ref", "a", "b", "a@example.com"));

        Assert.Equal(7, customer.Id);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal(_handler.Requests[0], _handler.Requests[1]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task ReportsUnavailableWithoutUpstreamDetails(HttpStatusCode status, string body)
    {
        _handler.Respond = _ => (status, body);

        var ex = await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindSubscriptionAsync("ref"));

        Assert.Equal(new BillingUnavailableException().Message, ex.Message);
    }

    private record RecordedRequest(string Url, string? Authorization, string? Body);

    private class StubHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = new();
        public Func<RecordedRequest, (HttpStatusCode Status, string Body)> Respond { get; set; } = _ => (HttpStatusCode.NotFound, "");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var recorded = new RecordedRequest(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body);
            lock (Requests)
            {
                Requests.Add(recorded);
            }

            var (status, content) = Respond(recorded);
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }
}
