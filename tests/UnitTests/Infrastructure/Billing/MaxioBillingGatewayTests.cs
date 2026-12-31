using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _maxio = new();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-key",
        Subdomain = "acme",
        ProductFamilyHandle = "my-family"
    };

    private MaxioBillingGateway Gateway() => new(new HttpClient(_maxio), Options.Create(_options),
        NullLogger<MaxioBillingGateway>.Instance);

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndUsesBasicAuth()
    {
        _maxio.Respond(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"a+b@example.com"}}""");

        var customer = await Gateway().FindCustomerAsync("a+b@example.com");

        Assert.Equal(7, customer!.Id);
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%40example.com", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9000/api/v1", "http://localhost:9000/api/v1/customers/1/subscriptions.json")]
    [InlineData("https://acme.ebilling.maxio.com/", "https://acme.ebilling.maxio.com/customers/1/subscriptions.json")]
    public async Task UsesTheBaseUrlOverrideAsGiven(string baseUrl, string expected)
    {
        _options.BaseUrl = baseUrl;
        _maxio.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListSubscriptionsAsync(1);

        Assert.Equal(expected, Assert.Single(_maxio.Requests).Url);
    }

    [Fact]
    public async Task ReadsEveryPageOfPlansInTheConfiguredFamilyAndSkipsArchivedOnes()
    {
        var fullPage = "[" + string.Join(",", Enumerable.Range(0, 200).Select(i => Product($"plan-{i}"))) + "]";
        _maxio.Respond(HttpStatusCode.OK, """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""");
        _maxio.Respond(HttpStatusCode.OK, fullPage);
        _maxio.Respond(HttpStatusCode.OK, $"[{Product("last")},{Product("gone", "\"2026-01-01T00:00:00Z\"")}]");

        var plans = await Gateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.All(plans, p => Assert.Equal("EUR", p.Currency));
        Assert.Equal("https://acme.chargify.com/product_families/handle:my-family/products.json?page=2&per_page=200",
            _maxio.Requests[2].Url);

        static string Product(string handle, string archivedAt = "null") =>
            "{\"product\":{\"handle\":\"" + handle + "\",\"name\":\"N\",\"price_in_cents\":100,\"interval\":1,"
            + "\"interval_unit\":\"month\",\"archived_at\":" + archivedAt + "}}";
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task SubscribesWithInvoiceBillingToSuitTheSite(bool relationshipInvoicing, string collectionMethod)
    {
        _maxio.Respond(HttpStatusCode.OK, "{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":"
            + (relationshipInvoicing ? "true" : "false") + "}}");
        _maxio.Respond(HttpStatusCode.Created,
            """{"subscription":{"id":5,"state":"active","reference":"u:pro","currency":"USD","product_price_in_cents":29900,"next_assessment_at":"2027-02-01T01:00:00+05:00","product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}""");

        var subscription = await Gateway().CreateSubscriptionAsync(3, "pro", "u:pro");

        Assert.Equal("pro", subscription.PlanHandle);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 1, 0, 0, TimeSpan.FromHours(5)), subscription.NextBillingAt);
        Assert.Equal(
            "{\"subscription\":{\"product_handle\":\"pro\",\"customer_id\":3,\"reference\":\"u:pro\","
            + "\"payment_collection_method\":\"" + collectionMethod + "\"}}",
            _maxio.Requests[1].Body);
    }

    [Fact]
    public async Task TreatsAMissingCustomerAsNull()
    {
        _maxio.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await Gateway().FindCustomerAsync("nobody"));
    }

    [Fact]
    public async Task RecognisesADuplicateReference()
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity,
            """{"errors":["Reference: must be unique - that value has been taken."]}""");

        await Assert.ThrowsAsync<DuplicateBillingReferenceException>(() =>
            Gateway().CreateCustomerAsync(new("u", "u@example.com", "U", "V")));
    }

    [Theory]
    [InlineData("""{"errors":["Payment profile: cannot be blank."]}""", "Payment profile: cannot be blank.")]
    [InlineData("""{"errors":{"customer":"is invalid"}}""", "customer: is invalid")]
    public async Task ReportsValidationErrors(string body, string expected)
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity, body);

        var ex = await Assert.ThrowsAsync<BillingRejectedException>(() =>
            Gateway().CreateCustomerAsync(new("u", "u@example.com", "U", "V")));

        Assert.Equal(expected, Assert.Single(ex.Errors));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(BillingConfigurationException))]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(BillingUnavailableException))]
    [InlineData(HttpStatusCode.BadGateway, typeof(BillingUnavailableException))]
    public async Task MapsFailures(HttpStatusCode status, Type expected)
    {
        _maxio.Respond(status, "not json");

        var ex = await Record.ExceptionAsync(() => Gateway().ListSubscriptionsAsync(1));

        Assert.IsType(expected, ex);
    }

    [Fact]
    public async Task ReportsMissingSettingsWithoutCallingMaxio()
    {
        _options.ApiKey = "";

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().FindCustomerAsync("u"));

        Assert.Empty(_maxio.Requests);
    }

    [Theory]
    [InlineData("GET", 3)]
    [InlineData("POST", 1)]
    public async Task RetriesOnlyReads(string method, int expectedAttempts)
    {
        for (var i = 0; i < 3; i++) _maxio.Respond(HttpStatusCode.ServiceUnavailable, "");
        using var throttle = new MaxioRequestThrottle();
        var client = new HttpClient(new MaxioTransportHandler(throttle) { InnerHandler = _maxio });

        await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "https://acme.chargify.com/x.json"));

        Assert.Equal(expectedAttempts, _maxio.Requests.Count);
        Assert.Equal(MaxioRequestThrottle.MaxConcurrentRequests, throttle.Slots.CurrentCount);
    }

    private record SentRequest(string Url, string? Authorization, string? Body);

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<SentRequest> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(new SentRequest(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
