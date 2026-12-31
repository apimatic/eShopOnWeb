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

public class MaxioBillingGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = new();
        public Queue<Func<HttpResponseMessage>> Responses { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return Responses.Dequeue()();
        }

        public void Respond(HttpStatusCode status, string json = "") => Responses.Enqueue(() =>
            new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    private readonly StubHandler _handler = new();

    private IBillingGateway CreateGateway(string? subdomain = "acme", string? baseUrl = null, string? apiKey = "test-key")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = apiKey,
            ["Maxio:Subdomain"] = subdomain,
            ["Maxio:ProductFamilyHandle"] = "plans",
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();

        var services = new ServiceCollection().AddLogging().AddMaxioBilling(configuration);
        services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => _handler));

        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private static string Product(string handle, long price, string extra = "") =>
        $$$"""{"product":{"handle":"{{{handle}}}","name":"{{{handle}}}","price_in_cents":{{{price}}},"interval":1,"interval_unit":"month"{{{extra}}}}}""";

    [Fact]
    public async Task ListsUnarchivedPlansOfTheConfiguredFamilyCheapestFirst()
    {
        _handler.Respond(HttpStatusCode.OK,
            $"[{Product("pro", 29900)},{Product("old", 100, ",\"archived_at\":\"2026-01-01T00:00:00Z\"")},{Product("basic", 2900)}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle));
        var request = _handler.Requests.Single().Request;
        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200",
            request.RequestUri!.AbsoluteUri);
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal("test-key:x", Encoding.ASCII.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
    }

    [Theory]
    [InlineData("http://localhost:9999")]
    [InlineData("http://localhost:9999/maxio")]
    [InlineData("http://localhost:9999/maxio/")]
    public async Task UsesTheBaseUrlOverrideAsGiven(string baseUrl)
    {
        _handler.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway(subdomain: null, baseUrl: baseUrl).ListPlansAsync();

        Assert.StartsWith(baseUrl.TrimEnd('/') + "/product_families/", _handler.Requests.Single().Request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task ReadsEveryPage()
    {
        _handler.Respond(HttpStatusCode.OK, $"[{string.Join(",", Enumerable.Range(0, 200).Select(i => Product($"p{i}", i)))}]");
        _handler.Respond(HttpStatusCode.OK, $"[{Product("last", 1000)}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
    }

    [Fact]
    public async Task SubscribesByInvoiceWithSnakeCaseFields()
    {
        _handler.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","reference":"ref-1","product_price_in_cents":29900,"currency":"USD",
             "next_assessment_at":"2027-01-31T21:37:16+05:00","cancel_at_end_of_period":null,"balance_in_cents":29900,
             "product":{"handle":"pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(42, "pro", "ref-1");

        Assert.Equal(
            """{"subscription":{"product_handle":"pro","customer_id":42,"payment_collection_method":"remittance","reference":"ref-1"}}""",
            _handler.Requests.Single().Body);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 21, 37, 16, TimeSpan.FromHours(5)), subscription.NextBillingDate);
    }

    [Fact]
    public async Task EncodesTheReferenceAndReturnsNullForAnUnknownCustomer()
    {
        _handler.Respond(HttpStatusCode.NotFound);

        var id = await CreateGateway().FindCustomerIdAsync("eshop:a+b@example.com");

        Assert.Null(id);
        Assert.Equal("?reference=eshop%3Aa%2Bb%40example.com", _handler.Requests.Single().Request.RequestUri!.Query);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, BillingError.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, BillingError.Misconfigured)]
    [InlineData(HttpStatusCode.InternalServerError, BillingError.Unavailable)]
    public async Task MapsFailedWritesWithoutRetryingThem(HttpStatusCode status, BillingError expected)
    {
        _handler.Respond(status, """{"errors":["Reference: must be unique"]}""");

        var exception = await Assert.ThrowsAsync<BillingException>(() =>
            CreateGateway().CreateCustomerAsync(Subscriber.Create("jane@example.com")));

        Assert.Equal(expected, exception.Error);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task RetriesTransientReadFailures()
    {
        _handler.Respond(HttpStatusCode.TooManyRequests);
        _handler.Responses.Enqueue(() => throw new HttpRequestException("connection reset"));
        _handler.Respond(HttpStatusCode.OK, """{"customer":{"id":5}}""");

        var id = await CreateGateway().FindCustomerIdAsync("ref");

        Assert.Equal(5, id);
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task ReportsMissingSettingsWithoutCallingOut()
    {
        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateGateway(apiKey: null).ListPlansAsync());

        Assert.Equal(BillingError.NotConfigured, exception.Error);
        Assert.Empty(_handler.Requests);
    }
}
