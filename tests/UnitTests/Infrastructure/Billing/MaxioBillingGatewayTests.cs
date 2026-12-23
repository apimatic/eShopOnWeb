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

public class MaxioBillingGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();
        public List<(HttpMethod Method, Uri Uri, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body = "") => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            var next = _responses.Dequeue();
            return new HttpResponseMessage(next.Status)
            {
                Content = new StringContent(next.Body, Encoding.UTF8, "application/json")
            };
        }
    }

    private readonly StubHandler _http = new();

    private IBillingGateway Gateway(string? baseUrl = null, string? apiKey = "test-key", string subdomain = "acme")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = apiKey,
            ["Maxio:Subdomain"] = subdomain,
            ["Maxio:ProductFamilyHandle"] = "store-plans",
            ["Maxio:BaseUrl"] = baseUrl,
        }).Build();

        var services = new ServiceCollection().AddLogging().AddMaxioBilling(configuration);
        services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _http);

        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private static string Product(string handle, long price) =>
        $$$"""{"product":{"handle":"{{{handle}}}","name":"{{{handle}}}","price_in_cents":{{{price}}},"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}}""";

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticates()
    {
        _http.Respond(HttpStatusCode.OK, $"[{Product("pro", 29900)},{Product("basic", 2900)}]");

        var plans = await Gateway().ListPlansAsync();

        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle));
        var request = Assert.Single(_http.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:store-plans/products.json?page=1&per_page=200",
            request.Uri.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999/billing/v1")]
    [InlineData("http://localhost:9999/billing/v1/")]
    public async Task UsesAConfiguredBaseUrlInPlaceOfTheSubdomain(string baseUrl)
    {
        _http.Respond(HttpStatusCode.NotFound);

        await Gateway(baseUrl).FindCustomerAsync("eshopweb:a+b@example.com");

        Assert.Equal("http://localhost:9999/billing/v1/customers/lookup.json?reference=eshopweb%3Aa%2Bb%40example.com",
            Assert.Single(_http.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task ReadsEveryPageOfPlans()
    {
        _http.Respond(HttpStatusCode.OK, $"[{string.Join(",", Enumerable.Range(0, 200).Select(i => Product($"p{i}", i)))}]");
        _http.Respond(HttpStatusCode.OK, $"[{Product("last", 1000)}]");

        Assert.Equal(201, (await Gateway().ListPlansAsync()).Count);
    }

    [Fact]
    public async Task SendsTheSubscriptionInTheDocumentedShape()
    {
        _http.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":29900,"currency":"USD",
             "next_assessment_at":"2027-01-23T18:52:29+05:00","customer":{"id":3},
             "product":{"handle":"pro","name":"Pro","price_in_cents":39900,"interval":1,"interval_unit":"month",
                        "product_family":{"handle":"store-plans"}}}}
            """);

        var created = await Gateway().CreateSubscriptionAsync(new NewSubscription(3, "pro", "r"));

        Assert.Equal(29900, created.PriceInCents);
        Assert.True(created.InCatalog);
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T18:52:29+05:00"), created.NextBillingAt);
        var body = Assert.Single(_http.Requests).Body;
        Assert.Contains("\"product_handle\":\"pro\",\"customer_id\":3,\"reference\":\"r\",\"payment_collection_method\":\"remittance\"", body);
        Assert.Contains("\"uniqueness_token\":\"", body);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique."]}""", "Reference: must be unique.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReadsBothErrorShapes(string body, string expected)
    {
        _http.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => Gateway().CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "c@example.com")));

        Assert.Equal(expected, Assert.Single(exception.Errors));
    }

    [Fact]
    public async Task RetriesAReadThroughABriefOutage()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable);
        _http.Respond(HttpStatusCode.OK, """{"customer":{"id":5,"reference":"r"}}""");

        Assert.Equal(5, (await Gateway().FindCustomerAsync("r"))!.Id);
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesAWrite()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable);

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription(1, "pro", "r")));

        Assert.True(exception.OutcomeUnknown);
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task DoesNotRetryARateLimit()
    {
        _http.Respond(HttpStatusCode.TooManyRequests);

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway().FindCustomerAsync("r"));

        Assert.NotNull(exception.RetryAfter);
        Assert.False(exception.OutcomeUnknown);
        Assert.Single(_http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ReportsRefusedCredentialsAsAConfigurationProblem(HttpStatusCode status)
    {
        _http.Respond(status);

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().FindCustomerAsync("r"));
    }

    [Fact]
    public async Task ReportsAMissingProductFamily()
    {
        _http.Respond(HttpStatusCode.NotFound);

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().ListPlansAsync());
    }

    [Fact]
    public async Task CallsNothingWhenNotConfigured()
    {
        var exception = await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway(apiKey: null).ListPlansAsync());

        Assert.Contains("Maxio:ApiKey", exception.Message);
        Assert.Empty(_http.Requests);
    }
}
