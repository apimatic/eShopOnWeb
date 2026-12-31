using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingProviderTests
{
    private const string SITE = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";
    private const string TAKEN = """{"errors":["Reference: must be unique - that value has been taken."]}""";
    private const string SUBSCRIPTION = """
        {"subscription":{"id":95953816,"state":"active","reference":"r:pro:1","currency":"EUR","product_price_in_cents":29950,
        "created_at":"2026-12-31T11:51:39+05:00","current_period_ends_at":"2027-01-31T11:51:39+05:00","next_assessment_at":"2027-01-31T11:51:39+05:00",
        "canceled_at":null,"cancel_at_end_of_period":false,"product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month","price_in_cents":29900}}}
        """;

    private static readonly BillingPlan _plan = new("pro", "Pro", null, 299m, "EUR", 1, "month");
    private static readonly BillingCustomer _customer = new(5, "r");

    private readonly StubHandler _handler = new();
    private readonly MaxioOptions _options = new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "plans" };

    private MaxioBillingProvider CreateProvider()
    {
        var options = Substitute.For<IOptionsSnapshot<MaxioOptions>>();
        options.Value.Returns(_options);
        return new MaxioBillingProvider(new HttpClient(_handler), options, NullLogger<MaxioBillingProvider>.Instance);
    }

    [Fact]
    public async Task ListsPlansOfConfiguredFamily()
    {
        _handler.Respond("/site.json", HttpStatusCode.OK, SITE);
        _handler.Respond("/product_families/handle:plans/products.json", HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","description":"All of it","price_in_cents":29999,"interval":3,"interval_unit":"month",
              "initial_charge_in_cents":500,"trial_interval":14,"trial_interval_unit":"day","trial_price_in_cents":null,"require_credit_card":true}},
             {"product":{"handle":null,"name":"No handle","price_in_cents":1,"interval":1,"interval_unit":"month"}}]
            """);

        var plan = Assert.Single(await CreateProvider().ListPlansAsync());

        Assert.Equal(new BillingPlan("pro", "Pro", "All of it", 299.99m, "EUR", 3, "month")
        {
            SetupFee = 5m,
            TrialPrice = 0m,
            TrialInterval = 14,
            TrialIntervalUnit = "day",
            RequiresPaymentMethod = true
        }, plan);
        Assert.All(_handler.Requests, r => Assert.Equal("Basic " + Convert.ToBase64String("test-key:x"u8), r.Authorization));
        Assert.All(_handler.Requests, r => Assert.StartsWith("https://acme.chargify.com/", r.Uri));
    }

    [Theory]
    [InlineData("http://localhost:1234/maxio")]
    [InlineData("http://localhost:1234/maxio/")]
    public async Task UsesBaseUrlInsteadOfSubdomain(string baseUrl)
    {
        _options.BaseUrl = baseUrl;
        _options.Subdomain = null;
        _handler.Respond("/maxio/customers/lookup.json", HttpStatusCode.NotFound, "");

        Assert.Null(await CreateProvider().FindCustomerAsync("a b"));

        Assert.Equal("http://localhost:1234/maxio/customers/lookup.json?reference=a%20b", Assert.Single(_handler.Requests).Uri);
    }

    [Fact]
    public async Task ReadsAllPages()
    {
        var full = "[" + string.Join(",", Enumerable.Repeat(SUBSCRIPTION, 200)) + "]";
        _handler.Respond("/customers/5/subscriptions.json", HttpStatusCode.OK, full);
        _handler.Respond("/customers/5/subscriptions.json", HttpStatusCode.OK, $"[{SUBSCRIPTION}]");

        Assert.Equal(201, (await CreateProvider().ListSubscriptionsAsync(_customer)).Count);
        Assert.Contains("page=2", _handler.Requests[1].Uri);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesSubscriptionThatIsInvoiced(bool relationshipInvoicing, string collectionMethod)
    {
        _handler.Respond("/site.json", HttpStatusCode.OK, SITE.Replace("true", relationshipInvoicing ? "true" : "false"));
        _handler.Respond("/subscriptions.json", HttpStatusCode.Created, SUBSCRIPTION);

        var subscription = await CreateProvider().TryCreateSubscriptionAsync(_customer, _plan, "r:pro:1");

        var sent = JsonDocument.Parse(_handler.Requests[1].Body!).RootElement.GetProperty("subscription");
        Assert.Equal("pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal(5, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("r:pro:1", sent.GetProperty("reference").GetString());
        Assert.Equal(collectionMethod, sent.GetProperty("payment_collection_method").GetString());
        Assert.Equal(299.50m, subscription!.Price);
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T11:51:39+05:00"), subscription.NextBillingAt);
    }

    [Fact]
    public async Task ReturnsNullGivenSubscriptionReferenceIsTaken()
    {
        _handler.Respond("/site.json", HttpStatusCode.OK, SITE);
        _handler.Respond("/subscriptions.json", HttpStatusCode.UnprocessableEntity, TAKEN);
        _handler.Respond("/subscriptions/lookup.json", HttpStatusCode.OK, SUBSCRIPTION);

        Assert.Null(await CreateProvider().TryCreateSubscriptionAsync(_customer, _plan, "r:pro:1"));
    }

    [Fact]
    public async Task ThrowsGivenCustomerIsInvalid()
    {
        _handler.Respond("/customers.json", HttpStatusCode.UnprocessableEntity, """{"errors":["Email address: must be a valid email address."]}""");
        _handler.Respond("/customers/lookup.json", HttpStatusCode.NotFound, "");

        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => CreateProvider().TryCreateCustomerAsync(new Subscriber("shopper")));

        Assert.False(exception.IsUnavailable);
        Assert.Contains("valid email", exception.Message);
    }

    [Fact]
    public async Task RepeatsRequestAfterTransientFailure()
    {
        _handler.Respond("/subscriptions/lookup.json", HttpStatusCode.BadGateway, "");
        _handler.Respond("/subscriptions/lookup.json", HttpStatusCode.OK, SUBSCRIPTION);

        Assert.NotNull(await CreateProvider().FindSubscriptionAsync("r:pro:1"));
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, 3)]
    [InlineData(HttpStatusCode.TooManyRequests, true, 1)]
    [InlineData(HttpStatusCode.Unauthorized, false, 1)]
    public async Task ThrowsGivenFailure(HttpStatusCode status, bool isUnavailable, int expectedRequests)
    {
        _handler.Respond("/customers/lookup.json", status, "");

        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => CreateProvider().FindCustomerAsync("r"));

        Assert.Equal(isUnavailable, exception.IsUnavailable);
        Assert.Equal(expectedRequests, _handler.Requests.Count);
        Assert.DoesNotContain("test-key", exception.ToString());
    }

    [Theory]
    [InlineData(null, "acme", "plans", null)]
    [InlineData("key", null, "plans", null)]
    [InlineData("key", "evil.example/", "plans", null)]
    [InlineData("key", "acme", null, null)]
    [InlineData("key", "acme", "plans", "not-a-url")]
    public async Task SendsNothingGivenUnusableSettings(string? apiKey, string? subdomain, string? family, string? baseUrl)
    {
        _options.ApiKey = apiKey;
        _options.Subdomain = subdomain;
        _options.ProductFamilyHandle = family;
        _options.BaseUrl = baseUrl;

        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => CreateProvider().FindCustomerAsync("r"));

        Assert.True(exception.IsUnavailable);
        Assert.Empty(_handler.Requests);
    }

    private record SentRequest(string Uri, string? Authorization, string? Body);

    /// <summary>Answers each path with the queued responses in order, repeating the last one.</summary>
    private class StubHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> _responses = new();

        public List<SentRequest> Requests { get; } = new();

        public void Respond(string path, HttpStatusCode status, string body)
        {
            if (!_responses.TryGetValue(path, out var queue))
            {
                _responses[path] = queue = new();
            }
            queue.Enqueue((status, body));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new SentRequest(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            var queue = _responses[request.RequestUri.AbsolutePath];
            var response = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            return new HttpResponseMessage(response.Status)
            {
                Content = new StringContent(response.Body, Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }
    }
}
