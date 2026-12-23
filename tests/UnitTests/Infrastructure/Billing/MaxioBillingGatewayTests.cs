using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string SITE = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";

    private readonly StubHandler _maxio = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "acme",
        ["Maxio:ProductFamilyHandle"] = "plans"
    };

    public MaxioBillingGatewayTests()
    {
        _maxio.On("GET /site.json", HttpStatusCode.OK, SITE);
    }

    private IBillingGateway CreateGateway()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSubscriptionBilling(new ConfigurationBuilder().AddInMemoryCollection(_settings).Build());
        services.ConfigureAll<HttpClientFactoryOptions>(o =>
            o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _maxio));
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private static string Product(string handle, string family = "plans", string extra = "") =>
        "{\"product\":{\"id\":1,\"handle\":\"" + handle + "\",\"name\":\"N\",\"price_in_cents\":29950,\"interval\":1,\"interval_unit\":\"month\"" + extra
        + ",\"product_family\":{\"handle\":\"" + family + "\"}}}";

    [Fact]
    public async Task DerivesBaseAddressFromSubdomainAndAuthenticatesWithApiKey()
    {
        _maxio.On("GET /customers/lookup.json?reference=a%2Bb", HttpStatusCode.OK, """{"customer":{"id":7}}""");

        Assert.Equal(7, await CreateGateway().FindCustomerIdAsync("a+b"));

        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("acme.chargify.com", request.Uri.Host);
        Assert.Equal("https", request.Uri.Scheme);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:1234/some/base")]
    [InlineData("http://localhost:1234/some/base/")]
    public async Task UsesBaseUrlOverrideIncludingItsPath(string baseUrl)
    {
        _settings["Maxio:BaseUrl"] = baseUrl;
        _settings["Maxio:Subdomain"] = null;
        _maxio.On("GET /some/base/customers/lookup.json?reference=x", HttpStatusCode.OK, """{"customer":{"id":7}}""");

        Assert.Equal(7, await CreateGateway().FindCustomerIdAsync("x"));
    }

    [Theory]
    [InlineData("Maxio:ApiKey", "")]
    [InlineData("Maxio:Subdomain", "")]
    [InlineData("Maxio:Subdomain", "evil.example.com/")]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:BaseUrl", "not a url")]
    public void RejectsInvalidSettings(string key, string value)
    {
        _settings[key] = value;

        var exception = Assert.Throws<OptionsValidationException>(CreateGateway);

        Assert.Contains(key, exception.Message);
    }

    [Fact]
    public async Task ListsActivePlansAcrossPagesCheapestFirst()
    {
        var firstPage = "[" + string.Join(",", Enumerable.Range(0, 200).Select(i => Product($"p{i}"))) + "]";
        var secondPage = "[" + Product("cheap").Replace("29950", "100") + ","
            + Product("old", extra: ""","archived_at":"2026-01-01T00:00:00Z" """) + ","
            + Product("card", extra: ""","require_credit_card":true""") + "]";
        _maxio.On("GET /product_families/handle:plans/products.json?page=1&per_page=200", HttpStatusCode.OK, firstPage);
        _maxio.On("GET /product_families/handle:plans/products.json?page=2&per_page=200", HttpStatusCode.OK, secondPage);
        var gateway = CreateGateway();

        var plans = await gateway.ListPlansAsync();

        Assert.Equal(202, plans.Count);
        Assert.Equal(("cheap", 1m, "EUR"), (plans[0].Handle, plans[0].Price, plans[0].Currency));
        Assert.Equal(299.50m, plans[1].Price);
        Assert.Equal("card", Assert.Single(plans, p => p.RequiresPaymentMethod).Handle);

        var requestCount = _maxio.Requests.Count;
        await gateway.ListPlansAsync();
        Assert.Equal(requestCount, _maxio.Requests.Count);
    }

    [Fact]
    public async Task FindsOnlyPlansInConfiguredFamily()
    {
        _maxio.On("GET /products/handle/gold.json", HttpStatusCode.OK, Product("gold"));
        _maxio.On("GET /products/handle/foreign.json", HttpStatusCode.OK, Product("foreign", family: "other"));
        _maxio.On("GET /products/handle/old.json", HttpStatusCode.OK, Product("old", extra: ""","archived_at":"2026-01-01T00:00:00Z" """));
        var gateway = CreateGateway();

        Assert.Equal("gold", (await gateway.FindPlanAsync("gold"))?.Handle);
        Assert.Null(await gateway.FindPlanAsync("foreign"));
        Assert.Null(await gateway.FindPlanAsync("old"));
        Assert.Null(await gateway.FindPlanAsync("missing"));
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesInvoicedSubscriptionAndMapsResponse(bool relationshipInvoicing, string expectedMethod)
    {
        _maxio.On("GET /site.json", HttpStatusCode.OK, SITE.Replace("true", relationshipInvoicing ? "true" : "false"));
        _maxio.On("POST /subscriptions.json", HttpStatusCode.Created, """
            {"subscription":{"id":9,"state":"active","reference":"r:1","product_price_in_cents":1999,"currency":"EUR",
            "next_assessment_at":"2027-01-23T15:04:08+05:00","created_at":"2026-12-23T15:04:08+05:00","cancel_at_end_of_period":null,
            "product":{"handle":"gold","name":"Gold","price_in_cents":2999,"interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(5, "gold", "r:1");

        var body = JsonDocument.Parse(_maxio.Requests.Last().Body!).RootElement.GetProperty("subscription");
        Assert.Equal(5, body.GetProperty("customer_id").GetInt64());
        Assert.Equal("gold", body.GetProperty("product_handle").GetString());
        Assert.Equal("r:1", body.GetProperty("reference").GetString());
        Assert.Equal(expectedMethod, body.GetProperty("payment_collection_method").GetString());

        Assert.Equal((9L, "active", 19.99m, "gold"), (subscription.Id, subscription.State, subscription.Price, subscription.PlanHandle));
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T10:04:08Z"), subscription.NextBillingDate);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique - that value has been taken."]}""", true)]
    [InlineData("""{"errors":["No payment method was on file for the $29.00 balance"]}""", false)]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", false)]
    public async Task ReportsRejections(string body, bool isDuplicateReference)
    {
        _maxio.On("POST /customers.json", HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRequestRejectedException>(
            () => CreateGateway().CreateCustomerAsync(new Subscriber("a@example.com", "a@example.com")));

        Assert.Equal(isDuplicateReference, exception.IsDuplicateReference);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true, false)]
    [InlineData(HttpStatusCode.Unauthorized, false, false)]
    public async Task NeverRepeatsFailedWrites(HttpStatusCode statusCode, bool isTransient, bool isOutcomeUnknown)
    {
        _maxio.On("POST /customers.json", statusCode, "HTTP Basic: Access denied.");

        var exception = await Assert.ThrowsAsync<BillingProviderException>(
            () => CreateGateway().CreateCustomerAsync(new Subscriber("a@example.com", "a@example.com")));

        Assert.Equal((isTransient, isOutcomeUnknown), (exception.IsTransient, exception.IsOutcomeUnknown));
        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task RetriesFailedReads()
    {
        _maxio.On("GET /customers/lookup.json?reference=x", HttpStatusCode.BadGateway, "");
        _maxio.On("GET /customers/lookup.json?reference=x", HttpStatusCode.OK, """{"customer":{"id":7}}""");

        Assert.Equal(7, await CreateGateway().FindCustomerIdAsync("x"));
        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Fact]
    public async Task ReportsNetworkFailureAsTransient()
    {
        _maxio.Failure = new HttpRequestException("connection refused");

        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => CreateGateway().FindCustomerIdAsync("x"));

        Assert.True(exception.IsTransient);
    }

    [Fact]
    public async Task CapsConcurrentRequests()
    {
        _maxio.Delay = TimeSpan.FromMilliseconds(50);
        var gateway = CreateGateway();

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => gateway.FindCustomerIdAsync($"x{i}")));

        Assert.Equal(MaxioConcurrencyLimiter.MAX_CONCURRENT_REQUESTS, _maxio.MaxInFlight);
    }

    private record RecordedRequest(Uri Uri, string? Authorization, string? Body);

    /// <summary>Answers scripted responses in order, repeating the last one; anything unscripted is a 404.</summary>
    private class StubHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, List<(HttpStatusCode Status, string Body)>> _responses = new();
        private readonly Dictionary<string, int> _calls = new();
        private int _inFlight;

        public List<RecordedRequest> Requests { get; } = new();
        public Exception? Failure { get; set; }
        public TimeSpan Delay { get; set; }
        public int MaxInFlight { get; private set; }

        public void On(string request, HttpStatusCode status, string body)
        {
            if (request.EndsWith("/site.json") || !_responses.ContainsKey(request))
            {
                _responses[request] = new();
            }
            _responses[request].Add((status, body));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var key = $"{request.Method} {request.RequestUri!.PathAndQuery}";
            (HttpStatusCode Status, string Body) response = (HttpStatusCode.NotFound, "");
            lock (_responses)
            {
                Requests.Add(new(request.RequestUri, request.Headers.Authorization?.ToString(), body));
                MaxInFlight = Math.Max(MaxInFlight, ++_inFlight);
                if (_responses.TryGetValue(key, out var scripted))
                {
                    var call = _calls[key] = _calls.GetValueOrDefault(key) + 1;
                    response = scripted[Math.Min(call, scripted.Count) - 1];
                }
            }

            await Task.Delay(Delay, cancellationToken);
            lock (_responses)
            {
                _inFlight--;
            }

            return Failure is not null
                ? throw Failure
                : new HttpResponseMessage(response.Status) { Content = new StringContent(response.Body, Encoding.UTF8, "application/json") };
        }
    }
}
