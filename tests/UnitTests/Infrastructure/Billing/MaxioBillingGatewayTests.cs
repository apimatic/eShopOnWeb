using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string SubscriptionJson = """
        {"subscription":{"id":42,"state":"active","reference":"r","product_price_in_cents":29900,"balance_in_cents":29900,
         "currency":"USD","next_assessment_at":"2027-01-23T10:00:00+05:00","current_period_ends_at":"2027-01-23T10:00:00+05:00",
         "payment_collection_method":"remittance","customer":{"id":7,"reference":"c"},
         "product":{"name":"Pro","handle":"pro","interval":1,"interval_unit":"month"}}}
        """;

    private readonly StubHandler _http = new();
    private readonly MaxioOptions _options = new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "family" };

    private MaxioBillingGateway CreateGateway()
    {
        var monitor = Substitute.For<IOptionsMonitor<MaxioOptions>>();
        monitor.CurrentValue.Returns(_options);
        var retry = new MaxioRetryHandler(TimeSpan.Zero) { InnerHandler = _http };
        return new MaxioBillingGateway(new HttpClient(retry), monitor, new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioBillingGateway>.Instance);
    }

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticatesWithTheApiKey()
    {
        _http.Respond(HttpStatusCode.NotFound);

        Assert.Null(await CreateGateway().FindCustomerAsync("eshop:a+b@example.com"));

        var request = Assert.Single(_http.Requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshop%3Aa%2Bb%40example.com", request.Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:1234/maxio")]
    [InlineData("http://localhost:1234/maxio/")]
    public async Task UsesTheBaseUrlOverrideAsGiven(string baseUrl)
    {
        _options.BaseUrl = baseUrl;
        _options.Subdomain = null;
        _http.Respond(HttpStatusCode.NotFound);

        await CreateGateway().FindSubscriptionAsync("r");

        Assert.Equal("http://localhost:1234/maxio/subscriptions/lookup.json?reference=r", Assert.Single(_http.Requests).Uri);
    }

    [Fact]
    public async Task CreatesAnInvoicedSubscriptionAndReadsTheResult()
    {
        _http.Respond(HttpStatusCode.Created, SubscriptionJson);

        var result = await CreateGateway().CreateSubscriptionAsync(new NewSubscription(7, "pro", "r"));

        var request = Assert.Single(_http.Requests);
        Assert.Equal("https://acme.chargify.com/subscriptions.json", request.Uri);
        Assert.Equal("""{"subscription":{"product_handle":"pro","customer_id":7,"reference":"r","payment_collection_method":"remittance"}}""",
            request.Body);
        Assert.Equal((42L, 7L, "active", "pro", 29900L), (result.Id, result.CustomerId, result.State, result.PlanHandle, result.PriceInCents));
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 10, 0, 0, TimeSpan.FromHours(5)), result.NextBillingAt);
    }

    [Fact]
    public async Task ListsUnarchivedProductsOfTheConfiguredFamily()
    {
        _http.Respond(HttpStatusCode.OK, """
            [{"product":{"name":"Pro","handle":"pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},
             {"product":{"name":"Old","handle":"old","price_in_cents":1,"interval":1,"archived_at":"2026-01-01T00:00:00Z"}}]
            """);
        _http.Respond(HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""");

        var plan = Assert.Single(await CreateGateway().ListPlansAsync());

        Assert.Equal(("pro", 29900L, "EUR"), (plan.Handle, plan.PriceInCents, plan.Currency));
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200",
            _http.Requests[0].Uri);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, BillingErrorKind.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, BillingErrorKind.ProviderError)]
    [InlineData(HttpStatusCode.InternalServerError, BillingErrorKind.Unavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, BillingErrorKind.RateLimited)]
    public async Task TranslatesFailuresAndNeverRetriesAWrite(HttpStatusCode status, BillingErrorKind expected)
    {
        _http.Respond(status, """{"errors":["Nope."]}""");

        var exception = await Assert.ThrowsAsync<BillingException>(
            () => CreateGateway().CreateSubscriptionAsync(new NewSubscription(7, "pro", "r")));

        Assert.Equal(expected, exception.Kind);
        Assert.Equal(expected == BillingErrorKind.Rejected, exception.Message.Contains("Nope."));
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task RetriesAReadThatFailsForAPassingReason()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable);
        _http.Respond(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"c"}}""");

        var customer = await CreateGateway().FindCustomerAsync("c");

        Assert.Equal(7, customer!.Id);
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task ReportsMissingSettingsWithoutCallingOut()
    {
        _options.ApiKey = "";

        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().FindCustomerAsync("c"));

        Assert.Equal(BillingErrorKind.NotConfigured, exception.Kind);
        Assert.Empty(_http.Requests);
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Uri, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body = "") => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            var (status, content) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }
}
