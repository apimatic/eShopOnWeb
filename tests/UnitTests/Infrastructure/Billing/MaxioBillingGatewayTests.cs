using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _handler = new();

    private static MaxioOptions Settings(string? baseUrl = null) => new()
    {
        ApiKey = "test-key",
        Subdomain = "acme",
        ProductFamilyHandle = "plans",
        BaseUrl = baseUrl
    };

    private MaxioBillingGateway CreateGateway(MaxioOptions? options = null)
    {
        options ??= Settings();
        var client = new HttpClient(_handler);
        if (options.Validate().Count == 0)
        {
            client.BaseAddress = options.GetBaseAddress();
        }
        return new MaxioBillingGateway(client, Options.Create(options), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioBillingGateway>.Instance);
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com/customers/lookup.json?reference=a%40b.com")]
    [InlineData("http://localhost:9999", "http://localhost:9999/customers/lookup.json?reference=a%40b.com")]
    [InlineData("https://gateway.test/api/v1/billing", "https://gateway.test/api/v1/billing/customers/lookup.json?reference=a%40b.com")]
    public async Task UsesBaseUrlWhenSetAndSubdomainOtherwise(string? baseUrl, string expected)
    {
        _handler.Respond(HttpStatusCode.NotFound);

        Assert.Null(await CreateGateway(Settings(baseUrl)).FindCustomerIdAsync("a@b.com"));

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(expected, request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesInvoicedSubscriptionForTheSiteArchitecture(bool relationshipInvoicing, string expected)
    {
        _handler.Respond(HttpStatusCode.OK,
            $$$"""{"site":{"currency":"EUR","relationship_invoicing_enabled":{{{(relationshipInvoicing ? "true" : "false")}}}}}""");
        _handler.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":100,"currency":"EUR",
             "created_at":"2026-01-01T00:00:00-05:00","next_assessment_at":"2026-02-01T00:00:00-05:00",
             "customer":{"id":3},"product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month",
             "product_family":{"handle":"plans"}}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(3, "pro", "r");

        Assert.Equal((7L, 3L, "pro", "plans"), (subscription.Id, subscription.CustomerId, subscription.PlanHandle, subscription.ProductFamilyHandle));
        var body = _handler.Requests[1].Body!;
        Assert.Contains($"\"payment_collection_method\":\"{expected}\"", body);
        Assert.Contains("\"product_handle\":\"pro\"", body);
        Assert.Contains("\"uniqueness_token\":", body);
    }

    [Fact]
    public async Task RecognizesATakenReference()
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() =>
            CreateGateway().CreateCustomerAsync(new("a@b.com", "a@b.com", "a", "Shopper")));

        Assert.True(exception.IsDuplicateReference);
    }

    [Fact]
    public async Task RetriesReads()
    {
        _handler.Respond(HttpStatusCode.ServiceUnavailable);
        _handler.Respond(HttpStatusCode.OK, """{"customer":{"id":5}}""");

        Assert.Equal(5, await CreateGateway().FindCustomerIdAsync("a"));
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task DoesNotRepeatWritesWithAnUnknownOutcome(HttpStatusCode status)
    {
        _handler.Respond(status);

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() =>
            CreateGateway().CreateCustomerAsync(new("a@b.com", "a@b.com", "a", "Shopper")));

        Assert.True(exception.OutcomeUnknown);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task RejectedCredentialsAreAConfigurationProblem()
    {
        _handler.Respond(HttpStatusCode.Unauthorized);

        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => CreateGateway().FindCustomerIdAsync("a"));
    }

    [Fact]
    public async Task MissingSettingsFailWithoutCallingOut()
    {
        var exception = await Assert.ThrowsAsync<BillingNotConfiguredException>(() =>
            CreateGateway(new MaxioOptions()).ListPlansAsync());

        Assert.Contains("Maxio:ApiKey", exception.Message);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ReadsEveryPageOfTheConfiguredFamily()
    {
        static string Products(int from, int count) => "[" + string.Join(",", Enumerable.Range(from, count).Select(i =>
            $$$"""{"product":{"handle":"p{{{i}}}","name":"P","price_in_cents":100,"interval":1,"interval_unit":"month"}}""")) + "]";
        _handler.Respond(HttpStatusCode.OK, """{"site":{"currency":"USD"}}""");
        _handler.Respond(HttpStatusCode.OK, Products(0, 200));
        _handler.Respond(HttpStatusCode.OK, Products(200, 1));

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=2&per_page=200",
            _handler.Requests[2].Url);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body = "") => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            var (status, content) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }
}
