using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

/// <summary>
/// Runs the gateway as registered, down to a stubbed network. Response bodies are abridged from the live API.
/// </summary>
public class MaxioBillingGatewayTests
{
    private const string PRO_PRODUCT = """
        {"id":1,"name":"Pro Plan","handle":"pro","description":null,"price_in_cents":29950,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}
        """;

    private const string PRO_SUBSCRIPTION = """
        {"subscription":{"id":95953706,"state":"active","reference":"ref","product_price_in_cents":29950,"currency":"USD",
        "next_assessment_at":"2027-01-31T11:32:27+05:00","current_period_ends_at":"2027-01-31T11:32:27+05:00","cancel_at_end_of_period":false,
        "created_at":"2026-12-31T11:32:27+05:00","product":
        """ + PRO_PRODUCT + "}}";

    private readonly StubHandler _maxio = new();
    private readonly IBillingGateway _gateway;

    public MaxioBillingGatewayTests()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:ProductFamilyHandle"] = "family",
            ["Maxio:BaseUrl"] = "https://maxio.test/v1"
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(configuration);
        services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        _gateway = services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    [Fact]
    public async Task ListsPlansOfConfiguredFamily()
    {
        _maxio.Respond(HttpStatusCode.OK, $$$"""
            [{"product":{{{PRO_PRODUCT}}}},
             {"product":{"name":"Old","handle":"old","price_in_cents":1,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":"2026-01-01T00:00:00Z"}},
             {"product":{"name":"No handle","handle":null,"price_in_cents":1,"interval":1,"interval_unit":"month","require_credit_card":false}}]
            """);
        _maxio.Respond(HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""");

        var plans = await _gateway.ListPlansAsync(default);

        Assert.Equal(new SubscriptionPlan("pro", "Pro Plan", null, 299.50m, "EUR", 1, "month", false), Assert.Single(plans));
        Assert.Equal("GET https://maxio.test/v1/product_families/handle:family/products.json?page=1&per_page=200", _maxio.Requests[0]);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), _maxio.Authorization);
    }

    [Fact]
    public async Task ReadsAllPagesOfPlansAndCachesCurrency()
    {
        var fullPage = "[" + string.Join(",", Enumerable.Repeat($$$"""{"product":{{{PRO_PRODUCT}}}}""", 200)) + "]";
        _maxio.Respond(HttpStatusCode.OK, fullPage);
        _maxio.Respond(HttpStatusCode.OK, "[]");
        _maxio.Respond(HttpStatusCode.OK, """{"site":{"currency":"USD"}}""");
        _maxio.Respond(HttpStatusCode.OK, "[]");

        Assert.Equal(200, (await _gateway.ListPlansAsync(default)).Count);
        await _gateway.ListPlansAsync(default);

        Assert.Equal(4, _maxio.Requests.Count);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Respond(HttpStatusCode.OK, $$$"""[{"product":{{{PRO_PRODUCT}}}}]""");
        _maxio.Respond(HttpStatusCode.NotFound);

        Assert.Null(Assert.Single(await _gateway.ListPlansAsync(default)).Currency);
    }

    [Fact]
    public async Task TreatsUnknownFamilyAsConfigurationError()
    {
        _maxio.Respond(HttpStatusCode.NotFound);

        await Assert.ThrowsAsync<BillingConfigurationException>(() => _gateway.ListPlansAsync(default));
    }

    [Fact]
    public async Task ReturnsNullForUnknownReferences()
    {
        _maxio.Respond(HttpStatusCode.NotFound);
        _maxio.Respond(HttpStatusCode.NotFound);

        Assert.Null(await _gateway.FindCustomerAsync("eshop:a+b@example.com", default));
        Assert.Null(await _gateway.FindSubscriptionAsync("ref", default));

        Assert.Equal("GET https://maxio.test/v1/customers/lookup.json?reference=eshop%3Aa%2Bb%40example.com", _maxio.Requests[0]);
        Assert.Equal("GET https://maxio.test/v1/subscriptions/lookup.json?reference=ref", _maxio.Requests[1]);
    }

    [Fact]
    public async Task CreatesCustomerWithRequiredFields()
    {
        _maxio.Respond(HttpStatusCode.Created, """{"customer":{"id":42}}""");

        var id = await _gateway.CreateCustomerAsync("ref", new Shopper("ann@example.com", "ann@example.com"), default);

        Assert.Equal(42, id);
        var customer = JsonDocument.Parse(_maxio.LastBody!).RootElement.GetProperty("customer");
        Assert.Equal("ann", customer.GetProperty("first_name").GetString());
        Assert.False(string.IsNullOrEmpty(customer.GetProperty("last_name").GetString()));
        Assert.Equal("ann@example.com", customer.GetProperty("email").GetString());
        Assert.Equal("ref", customer.GetProperty("reference").GetString());
    }

    [Fact]
    public async Task CreatesSubscriptionBilledByInvoice()
    {
        _maxio.Respond(HttpStatusCode.Created, PRO_SUBSCRIPTION);

        var subscription = await _gateway.CreateSubscriptionAsync(42, "pro", "ref", default);

        Assert.Equal("""{"subscription":{"customer_id":42,"product_handle":"pro","reference":"ref","payment_collection_method":"remittance"}}""", _maxio.LastBody);
        Assert.Equal(95953706, subscription.Id);
        Assert.Equal("pro", subscription.PlanHandle);
        Assert.Equal(299.50m, subscription.Price);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 11, 32, 27, TimeSpan.FromHours(5)), subscription.NextBillingDate);
    }

    [Fact]
    public async Task ListsSubscriptionsThatHaveNoProduct()
    {
        _maxio.Respond(HttpStatusCode.OK, """[{"subscription":{"id":1,"state":"active","product":null}}]""");

        Assert.Null(Assert.Single(await _gateway.ListSubscriptionsAsync(42, default)).PlanHandle);
    }

    [Theory]
    [InlineData("""{"errors":["No payment method was on file"]}""", "No payment method was on file")]
    [InlineData("""{"errors":{"customer":"is invalid"}}""", "customer: is invalid")]
    [InlineData("<html>", "The billing system gave no details.")]
    public async Task ReportsReasonOfRejection(string body, string expected)
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity, body);

        var ex = await Assert.ThrowsAsync<BillingRejectedException>(() => _gateway.CreateSubscriptionAsync(42, "pro", "ref", default));

        Assert.Equal(expected, ex.Message);
    }

    [Fact]
    public async Task RetriesReads()
    {
        _maxio.Respond(HttpStatusCode.TooManyRequests);
        _maxio.Respond(HttpStatusCode.BadGateway);
        _maxio.Respond(HttpStatusCode.OK, """{"customer":{"id":42}}""");

        Assert.Equal(42, await _gateway.FindCustomerAsync("ref", default));
    }

    [Fact]
    public async Task DoesNotRetryWrites()
    {
        _maxio.Respond(HttpStatusCode.InternalServerError);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _gateway.CreateSubscriptionAsync(42, "pro", "ref", default));

        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task ReportsRefusedCredentialsWithoutRevealingThem()
    {
        _maxio.Respond(HttpStatusCode.Unauthorized);

        var ex = await Assert.ThrowsAsync<BillingConfigurationException>(() => _gateway.FindCustomerAsync("ref", default));

        Assert.DoesNotContain("test-key", ex.Message);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode, string)> _responses = new();

        public List<string> Requests { get; } = new();
        public string? Authorization { get; private set; }
        public string? LastBody { get; private set; }

        public void Respond(HttpStatusCode statusCode, string body = "") => _responses.Enqueue((statusCode, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");
            Authorization = request.Headers.Authorization?.ToString();
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

            var (statusCode, body) = _responses.Dequeue();
            return new HttpResponseMessage(statusCode) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
