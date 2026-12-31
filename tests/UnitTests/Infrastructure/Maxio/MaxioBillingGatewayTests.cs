using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>Runs the gateway as registered in the app, with only the network replaced.</summary>
public class MaxioBillingGatewayTests
{
    private const string Site = """{"site":{"currency":"USD","relationship_invoicing_enabled":true}}""";

    private readonly StubNetwork _network = new();

    private IBillingGateway CreateGateway(string? baseUrl = null, string? apiKey = "test-key")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = apiKey,
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "my-family",
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptions(configuration);
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>().ConfigurePrimaryHttpMessageHandler(() => _network);

        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    [Fact]
    public async Task DerivesTheBaseAddressFromTheSubdomainAndAuthenticates()
    {
        _network.Respond(HttpStatusCode.NotFound);

        Assert.Null(await CreateGateway().FindCustomerAsync("eshop:a+b@example.com", default));

        var request = Assert.Single(_network.Requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshop%3Aa%2Bb%40example.com", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), request.Authorization);
    }

    [Theory]
    [InlineData("https://billing.example.test/api/v1/billing")]
    [InlineData("https://billing.example.test/api/v1/billing/")]
    public async Task UsesTheBaseUrlOverrideIncludingItsPath(string baseUrl)
    {
        _network.Respond(HttpStatusCode.NotFound);

        await CreateGateway(baseUrl).FindCustomerAsync("x", default);

        Assert.Equal("https://billing.example.test/api/v1/billing/customers/lookup.json?reference=x",
            Assert.Single(_network.Requests).Url);
    }

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamilyCheapestFirst()
    {
        _network.Respond(HttpStatusCode.OK, Site);
        _network.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"basic","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":true,"archived_at":null}},
             {"product":{"handle":null,"name":"No handle","price_in_cents":1,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":"2020-01-01T00:00:00-05:00"}}]
            """);

        var plans = await CreateGateway().ListPlansAsync(default);

        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle));
        Assert.True(plans[0].RequiresPaymentMethod);
        Assert.Equal("USD", plans[1].Currency);
        Assert.Equal("https://acme.chargify.com/product_families/handle:my-family/products.json?page=1&per_page=200",
            _network.Requests[1].Url);
    }

    [Fact]
    public async Task ReadsEveryPageOfSubscriptions()
    {
        static string Page(int first, int count) => "[" + string.Join(",", Enumerable.Range(first, count).Select(i =>
            $$$"""{"subscription":{"id":{{{i}}},"state":"active","product_price_in_cents":1,"next_assessment_at":"2030-01-01T00:00:00-05:00"}}""")) + "]";
        _network.Respond(HttpStatusCode.OK, Site);
        _network.Respond(HttpStatusCode.OK, Page(1, 200));
        _network.Respond(HttpStatusCode.OK, Page(201, 3));

        var subscriptions = await CreateGateway().ListSubscriptionsAsync(7, default);

        Assert.Equal(203, subscriptions.Count);
        Assert.EndsWith("customers/7/subscriptions.json?page=2&per_page=200", _network.Requests[2].Url);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesAnInvoiceBilledSubscriptionNamedForTheSiteArchitecture(bool relationshipInvoicing, string method)
    {
        _network.Respond(HttpStatusCode.OK,
            $$$"""{"site":{"currency":"EUR","relationship_invoicing_enabled":{{{(relationshipInvoicing ? "true" : "false")}}}}}""");
        _network.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":5,"reference":"r","state":"active","product_price_in_cents":2900,
              "next_assessment_at":"2030-02-01T10:00:00-05:00","product":{"handle":"basic","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}}
            """);

        var created = await CreateGateway().CreateSubscriptionAsync(new NewSubscription(7, "basic", "r"), default);

        Assert.Equal(("basic", 2900L, "EUR"), (created.PlanHandle, created.PriceInCents, created.Currency));
        Assert.Equal(new DateTimeOffset(2030, 2, 1, 15, 0, 0, TimeSpan.Zero), created.NextBillingAt);
        var body = _network.Requests[1].Body!;
        Assert.Contains($"\"payment_collection_method\":\"{method}\"", body);
        Assert.Contains("\"product_handle\":\"basic\"", body);
        Assert.Contains("\"customer_id\":7", body);
        Assert.Contains("\"uniqueness_token\":\"", body);
    }

    [Fact]
    public async Task ReportsValidationErrorsAsRejected()
    {
        _network.Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique."]}""");

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => CreateGateway()
            .CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "a@example.com"), default));

        Assert.Equal("Reference: must be unique.", Assert.Single(exception.Errors));
    }

    [Fact]
    public async Task RetriesATransientReadFailure()
    {
        _network.Respond(HttpStatusCode.BadGateway);
        _network.Respond(HttpStatusCode.OK, """{"customer":{"id":9}}""");

        var customer = await CreateGateway().FindCustomerAsync("r", default);

        Assert.Equal(9, customer!.Id);
        Assert.Equal(2, _network.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesAWrite()
    {
        _network.Respond(HttpStatusCode.BadGateway);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway()
            .CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "a@example.com"), default));

        Assert.Single(_network.Requests);
    }

    [Fact]
    public async Task ReportsMissingConfigurationWithoutCallingOut()
    {
        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway(apiKey: "").FindCustomerAsync("r", default));

        Assert.Empty(_network.Requests);
    }

    private sealed class StubNetwork : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body = "") => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));

            var (status, responseBody) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
