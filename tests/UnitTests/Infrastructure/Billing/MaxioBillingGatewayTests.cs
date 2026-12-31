using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.UnitTests.Builders;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string SubscriptionJson = """
        {"subscription":{"id":9,"state":"active","reference":"r","currency":"EUR","product_price_in_cents":1999,
         "next_assessment_at":"2027-01-31T14:00:53+05:00","cancel_at_end_of_period":null,
         "product":{"handle":"gold","name":"Gold","price_in_cents":2500,"interval":1,"interval_unit":"month"}}}
        """;

    private static readonly SubscriptionPlan _plan = new("gold", "Gold", null, 10m, "USD", 1, "month", RequiresPaymentMethod: false);

    private readonly StubHandler _maxio = new();
    private readonly MaxioOptions _options = new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "plans" };

    private MaxioBillingGateway CreateGateway()
    {
        var options = Substitute.For<IOptionsSnapshot<MaxioOptions>>();
        options.Value.Returns(_options);
        return new MaxioBillingGateway(new HttpClient(_maxio), options, new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioBillingGateway>.Instance, new ImmediateTimeProvider());
    }

    [Fact]
    public async Task DerivesAddressFromSubdomainAndAuthenticatesWithApiKey()
    {
        _maxio.Enqueue(HttpStatusCode.OK, """{"customer":{"id":5}}""");

        var id = await CreateGateway().FindCustomerIdAsync("a+b@example.com");

        Assert.Equal(5, id);
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%40example.com", request.Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999")]
    [InlineData("http://localhost:9999/")]
    [InlineData("http://localhost:9999/billing/v1")]
    public async Task UsesBaseUrlInsteadOfSubdomainWhenSet(string baseUrl)
    {
        _options.BaseUrl = baseUrl;
        _maxio.Enqueue(HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerIdAsync("x"));

        Assert.Equal($"{baseUrl.TrimEnd('/')}/customers/lookup.json?reference=x", Assert.Single(_maxio.Requests).Uri);
    }

    [Fact]
    public async Task ReadsAllPagesOfPlansAndSkipsUnusableOnes()
    {
        static string Product(int cents, string extra) => $$$"""{"product":{"name":"P","price_in_cents":{{{cents}}},"interval":1,"interval_unit":"month",{{{extra}}}}}""";
        var fullPage = Enumerable.Range(1, 200).Select(i => Product(i + 5000, $"\"handle\":\"p{i}\""));
        _maxio.Enqueue(HttpStatusCode.OK, $"[{string.Join(",", fullPage)}]");
        _maxio.Enqueue(HttpStatusCode.OK, "[" + string.Join(",",
            Product(2950, "\"handle\":\"cheap\",\"require_credit_card\":true"),
            Product(1, "\"handle\":null"),
            Product(1, "\"handle\":\"old\",\"archived_at\":\"2020-01-01T00:00:00Z\"")) + "]");
        _maxio.Enqueue(HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Equal(new SubscriptionPlan("cheap", "P", null, 29.50m, "EUR", 1, "month", true), plans[0]);
        Assert.EndsWith("/product_families/handle:plans/products.json?page=2&per_page=200", _maxio.Requests[1].Uri);
    }

    [Theory]
    [InlineData(false, "remittance")]
    [InlineData(true, null)]
    public async Task CreatesSubscriptionWithoutBypassingPaymentMethodRequirement(bool requiresPaymentMethod, string? expectedCollection)
    {
        _maxio.Enqueue(HttpStatusCode.Created, SubscriptionJson);

        var subscription = await CreateGateway().CreateSubscriptionAsync(5, _plan with { RequiresPaymentMethod = requiresPaymentMethod }, "r");

        Assert.Equal(19.99m, subscription.Price);
        Assert.Equal("EUR", subscription.Currency);
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T14:00:53+05:00"), subscription.NextBillingDate);

        using var body = JsonDocument.Parse(_maxio.Requests[0].Body!);
        Assert.NotEmpty(body.RootElement.GetProperty("uniqueness_token").GetString()!);
        var sent = body.RootElement.GetProperty("subscription");
        Assert.Equal("gold", sent.GetProperty("product_handle").GetString());
        Assert.Equal(5, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("r", sent.GetProperty("reference").GetString());
        Assert.Equal(expectedCollection, sent.TryGetProperty("payment_collection_method", out var method) ? method.GetString() : null);
    }

    [Fact]
    public async Task RetriesCreateWithTheSameUniquenessToken()
    {
        _maxio.Enqueue(HttpStatusCode.BadGateway, "");
        _maxio.Enqueue(new HttpRequestException("reset"));
        _maxio.Enqueue(HttpStatusCode.Created, SubscriptionJson);

        await CreateGateway().CreateSubscriptionAsync(5, _plan, "r");

        Assert.Equal(3, _maxio.Requests.Count);
        Assert.Single(_maxio.Requests.Select(r => r.Body).Distinct());
    }

    [Theory]
    [InlineData(409, """{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""")]
    [InlineData(422, """{"errors":["Reference: must be unique - that value has been taken."]}""")]
    public async Task ReportsDuplicates(int status, string body)
    {
        _maxio.Enqueue((HttpStatusCode)status, body);

        await Assert.ThrowsAsync<BillingDuplicateException>(() => CreateGateway().CreateSubscriptionAsync(5, _plan, "r"));
    }

    [Theory]
    [InlineData("""{"errors":["Payment profile: cannot be blank."]}""", "Payment profile: cannot be blank.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    [InlineData("nonsense", "The billing service rejected the request.")]
    public async Task ReportsRejections(string body, string expectedMessage)
    {
        _maxio.Enqueue(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRequestRejectedException>(() => CreateGateway().CreateSubscriptionAsync(5, _plan, "r"));

        Assert.Equal(expectedMessage, exception.Message);
    }

    [Theory]
    [InlineData(401, 1)]
    [InlineData(429, 1)]
    [InlineData(503, 3)]
    public async Task ReportsUnavailableAndOnlyRetriesTransientFailures(int status, int expectedAttempts)
    {
        for (var i = 0; i < expectedAttempts; i++) _maxio.Enqueue((HttpStatusCode)status, "secret diagnostics");

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerIdAsync("x"));

        Assert.Equal(expectedAttempts, _maxio.Requests.Count);
        Assert.DoesNotContain("secret", exception.Message);
    }

    [Fact]
    public async Task ReportsUnavailableForUnknownProductFamily()
    {
        _maxio.Enqueue(HttpStatusCode.NotFound, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().ListPlansAsync());
    }

    [Fact]
    public async Task SendsNothingWhenNotConfigured()
    {
        _options.ApiKey = null;

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().ListPlansAsync());

        Assert.Empty(_maxio.Requests);
    }

    private record SentRequest(string Uri, string? Authorization, string? Body);

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public List<SentRequest> Requests { get; } = new();

        public void Enqueue(HttpStatusCode status, string body)
            => _responses.Enqueue(() => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        public void Enqueue(Exception exception) => _responses.Enqueue(() => throw exception);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new SentRequest(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return _responses.Dequeue()();
        }
    }
}
