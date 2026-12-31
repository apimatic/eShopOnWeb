using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _replies = new();

        public List<(HttpMethod Method, string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public StubHandler Reply(HttpStatusCode status, string body = "")
        {
            _replies.Enqueue((status, body));
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            var (status, body) = _replies.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private readonly StubHandler _maxio = new();
    private readonly MaxioSettings _settings = new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "plans" };

    private MaxioBillingGateway Gateway()
    {
        var retry = new MaxioRetryHandler(TimeSpan.Zero) { InnerHandler = _maxio };
        var client = new HttpClient(retry) { BaseAddress = _settings.GetBaseAddress() };
        return new MaxioBillingGateway(client, Options.Create(_settings), NullLogger<MaxioBillingGateway>.Instance);
    }

    private static string Product(string handle, string family = "plans", string? archivedAt = null) =>
        JsonSerializer.Serialize(new
        {
            product = new
            {
                handle,
                name = handle,
                price_in_cents = 2900,
                interval = 1,
                interval_unit = "month",
                require_credit_card = false,
                archived_at = archivedAt,
                product_family = new { handle = family }
            }
        });

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndSignsWithTheApiKey()
    {
        _maxio.Reply(HttpStatusCode.NotFound);

        var customer = await Gateway().FindCustomerAsync("a+b@example.com");

        Assert.Null(customer);
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%40example.com", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Fact]
    public async Task UsesTheBaseUrlOverrideVerbatimIncludingItsPath()
    {
        _settings.BaseUrl = "http://localhost:9999/maxio";
        _maxio.Reply(HttpStatusCode.NotFound);

        await Gateway().FindSubscriptionAsync("ref");

        Assert.Equal("http://localhost:9999/maxio/subscriptions/lookup.json?reference=ref", _maxio.Requests[0].Url);
    }

    [Fact]
    public async Task ListsThePlansOfTheConfiguredFamily()
    {
        _maxio.Reply(HttpStatusCode.OK, $"[{Product("pro")},{Product("old", archivedAt: "2020-01-01T00:00:00Z")}]");

        var plans = await Gateway().ListPlansAsync();

        Assert.Equal("pro", Assert.Single(plans).Handle);
        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200",
            _maxio.Requests[0].Url);
    }

    [Fact]
    public async Task ReadsEveryPageOfPlans()
    {
        var fullPage = string.Join(",", Enumerable.Range(0, 200).Select(i => Product($"p{i}")));
        _maxio.Reply(HttpStatusCode.OK, $"[{fullPage}]").Reply(HttpStatusCode.OK, $"[{Product("last")}]");

        var plans = await Gateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Contains("page=2", _maxio.Requests[1].Url);
    }

    [Fact]
    public async Task DoesNotOfferAProductFromAnotherFamily()
    {
        _maxio.Reply(HttpStatusCode.OK, Product("pro", family: "something-else"));

        Assert.Null(await Gateway().FindPlanAsync("pro"));
    }

    [Fact]
    public async Task CreatesAnInvoicedSubscriptionAndReadsTheNextBillingDate()
    {
        _maxio.Reply(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":2900,"currency":"USD",
             "next_assessment_at":"2030-02-01T10:00:00-05:00","product":{"handle":"basic","product_family":{"handle":"plans"}}}}
            """);

        var subscription = await Gateway().CreateSubscriptionAsync(42, "basic", "r");

        using var sent = JsonDocument.Parse(_maxio.Requests[0].Body!);
        var body = sent.RootElement.GetProperty("subscription");
        Assert.Equal("basic", body.GetProperty("product_handle").GetString());
        Assert.Equal(42, body.GetProperty("customer_id").GetInt64());
        Assert.Equal("r", body.GetProperty("reference").GetString());
        Assert.Equal("remittance", body.GetProperty("payment_collection_method").GetString());
        Assert.Equal(DateTimeOffset.Parse("2030-02-01T10:00:00-05:00"), subscription.NextBillingAt);
        Assert.True(subscription.IsCatalogPlan);
    }

    [Theory]
    [InlineData("""{"errors":["First problem.","Second problem."]}""", "First problem. Second problem.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReportsWhyMaxioRejectedARequest(string body, string expected)
    {
        _maxio.Reply(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway().CreateSubscriptionAsync(1, "basic", "r"));

        Assert.Equal(BillingErrorKind.Rejected, exception.Kind);
        Assert.Equal(expected, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingErrorKind.Misconfigured)]
    [InlineData(HttpStatusCode.InternalServerError, BillingErrorKind.Unavailable)]
    public async Task NeverReplaysAWrite(HttpStatusCode status, BillingErrorKind expected)
    {
        _maxio.Reply(status);

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway().CreateSubscriptionAsync(1, "basic", "r"));

        Assert.Equal(expected, exception.Kind);
        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task RetriesAThrottledRead()
    {
        _maxio.Reply(HttpStatusCode.TooManyRequests).Reply(HttpStatusCode.OK, "[]");

        Assert.Empty(await Gateway().ListSubscriptionsAsync(1));
        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Fact]
    public async Task TreatsAMissingProductFamilyAsMisconfiguration()
    {
        _maxio.Reply(HttpStatusCode.NotFound);

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListPlansAsync());

        Assert.Equal(BillingErrorKind.Misconfigured, exception.Kind);
    }

    [Fact]
    public async Task CallsNothingWhenSettingsAreMissing()
    {
        _settings.ApiKey = "";

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListPlansAsync());

        Assert.Equal(BillingErrorKind.Misconfigured, exception.Kind);
        Assert.Empty(_maxio.Requests);
    }
}
