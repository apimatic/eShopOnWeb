using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private const string SITE = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";
    private const string SUBSCRIPTION = """
        {"subscription":{"id":7,"state":"active","reference":"r:pro:1","product_price_in_cents":29900,"currency":"EUR",
        "next_assessment_at":"2027-02-01T02:00:00+05:00","current_period_ends_at":"2027-02-02T02:00:00+05:00",
        "cancel_at_end_of_period":false,"created_at":"2027-01-01T02:00:00+05:00",
        "product":{"handle":"pro","name":"Pro Plan","price_in_cents":39900,"interval":1,"interval_unit":"month"}}}
        """;

    private readonly StubHandler _maxio = new();

    [Theory]
    [InlineData("acme", null, "https://acme.chargify.com/")]
    [InlineData("acme", "", "https://acme.chargify.com/")]
    [InlineData("acme", "http://localhost:9000", "http://localhost:9000/")]
    [InlineData(null, "https://proxy.example.com/maxio/v1/", "https://proxy.example.com/maxio/v1/")]
    public async Task SendsAuthenticatedRequestsBelowBaseAddress(string? subdomain, string? baseUrl, string expectedBase)
    {
        _maxio.On("customers/lookup.json", """{"customer":{"id":5,"reference":"a b"}}""");

        var customer = await CreateGateway(subdomain, baseUrl).FindCustomerAsync("a b", default);

        Assert.Equal(5, customer!.Id);
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal($"{expectedBase}customers/lookup.json?reference=a%20b", request.Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key:x")), request.Authorization);
    }

    [Theory]
    [InlineData(null, "acme", null)]
    [InlineData("key", null, null)]
    [InlineData("key", "evil.example.com/", null)]
    [InlineData("key", "acme", "not a url")]
    public async Task FailsWithoutCallingMaxioGivenInvalidSettings(string? apiKey, string? subdomain, string? baseUrl)
    {
        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway(subdomain, baseUrl, apiKey).FindCustomerAsync("r", default));

        Assert.Empty(_maxio.Requests);
    }

    [Fact]
    public async Task MapsPlansAcrossPagesAndSkipsUnusableOnes()
    {
        static string Product(string handle, string extra = "") =>
            """{"product":{"handle":HANDLE,"name":"n","price_in_cents":2950,"interval":3,"interval_unit":"month"EXTRA}}"""
                .Replace("HANDLE", handle).Replace("EXTRA", extra);
        _maxio.On("site.json", SITE);
        _maxio.On("page=1", $"[{string.Join(',', Enumerable.Range(0, 200).Select(i => Product($"\"p{i}\"")))}]");
        _maxio.On("page=2", $"""
            [{Product("\"last\"", ",\"require_credit_card\":true,\"initial_charge_in_cents\":500,\"trial_interval\":14,\"trial_interval_unit\":\"day\"")},
            {Product("null")},{Product("\"old\"", ",\"archived_at\":\"2026-01-01T00:00:00Z\"")}]
            """);

        var plans = await CreateGateway().ListPlansAsync(default);

        Assert.Equal(201, plans.Count);
        Assert.Equal(new SubscriptionPlan("p0", "n", null, 29.5m, "EUR", 3, "month", null, null, false), plans[0]);
        Assert.Equal(new SubscriptionPlan("last", "n", null, 29.5m, "EUR", 3, "month", 5m, new PlanTrial(0m, 14, "day"), true), plans[200]);
        Assert.Contains(_maxio.Requests, r => r.Uri.Contains("/product_families/handle:my-family/products.json?"));
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.On("site.json", "", HttpStatusCode.Forbidden);
        _maxio.On("products.json", """[{"product":{"handle":"pro","name":"Pro","price_in_cents":100,"interval":1,"interval_unit":"month"}}]""");

        Assert.Null(Assert.Single(await CreateGateway().ListPlansAsync(default)).Currency);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesInvoicedSubscription(bool relationshipInvoicing, string expectedMethod)
    {
        _maxio.On("site.json", SITE.Replace("true", relationshipInvoicing ? "true" : "false"));
        _maxio.On("subscriptions.json", SUBSCRIPTION, HttpStatusCode.Created);

        var subscription = await CreateGateway().CreateSubscriptionAsync(42, "pro", "r:pro:1", default);

        Assert.Equal(299m, subscription.Price);
        Assert.Equal("Pro Plan", subscription.PlanName);
        Assert.Equal(DateTimeOffset.Parse("2027-02-01T02:00:00+05:00"), subscription.NextBillingDate);
        var body = JsonDocument.Parse(_maxio.Requests.Last().Body!).RootElement.GetProperty("subscription");
        Assert.Equal(4, body.EnumerateObject().Count());
        Assert.Equal(42, body.GetProperty("customer_id").GetInt64());
        Assert.Equal("pro", body.GetProperty("product_handle").GetString());
        Assert.Equal("r:pro:1", body.GetProperty("reference").GetString());
        Assert.Equal(expectedMethod, body.GetProperty("payment_collection_method").GetString());
    }

    [Theory]
    [InlineData("\"active\"", "\"canceled\"")]
    [InlineData("\"active\"", "\"on_hold\"")]
    [InlineData("\"cancel_at_end_of_period\":false", "\"cancel_at_end_of_period\":true")]
    public async Task ReportsNoNextBillingDateWhenNothingWillBeBilled(string from, string to)
    {
        _maxio.On("customers/42/subscriptions.json", $"[{SUBSCRIPTION.Replace(from, to)}]");

        Assert.Null(Assert.Single(await CreateGateway().ListSubscriptionsAsync(42, default)).NextBillingDate);
    }

    [Fact]
    public async Task ReturnsNullGivenUnknownReference()
    {
        var gateway = CreateGateway();

        Assert.Null(await gateway.FindCustomerAsync("r", default));
        Assert.Null(await gateway.FindSubscriptionAsync("r", default));
    }

    [Theory]
    [InlineData("""{"errors":["Email: is bad.","Other."]}""", "Email: is bad. Other.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReportsRejectionReasonsInBothSpecifiedShapes(string body, string expected)
    {
        _maxio.On("customers.json", body, HttpStatusCode.UnprocessableEntity);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(CreateCustomer);

        Assert.Equal(expected, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "", typeof(BillingException))]
    [InlineData(HttpStatusCode.OK, "<html>", typeof(BillingException))]
    [InlineData(HttpStatusCode.OK, "{}", typeof(BillingException))]
    [InlineData(HttpStatusCode.TooManyRequests, "", typeof(BillingUnavailableException))]
    [InlineData(HttpStatusCode.BadGateway, "", typeof(BillingUnavailableException))]
    public async Task ClassifiesFailuresAndNeverResendsWrites(HttpStatusCode status, string body, Type expected)
    {
        _maxio.On("customers.json", body, status);

        await Assert.ThrowsAsync(expected, CreateCustomer);

        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task RetriesReadsAfterTransientFailure()
    {
        _maxio.On("lookup.json", "", HttpStatusCode.ServiceUnavailable, times: 1);
        _maxio.On("lookup.json", SUBSCRIPTION);

        Assert.Equal(7, (await CreateGateway().FindSubscriptionAsync("r", default))!.Id);
        Assert.Equal(2, _maxio.Requests.Count);
    }

    private Task CreateCustomer() =>
        CreateGateway().CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "a@example.com"), default);

    /// <summary>Goes through the real registration, so settings binding and the handler pipeline are covered.</summary>
    private IBillingGateway CreateGateway(string? subdomain = "acme", string? baseUrl = null, string? apiKey = "key")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = apiKey,
            ["Maxio:Subdomain"] = subdomain,
            ["Maxio:ProductFamilyHandle"] = "my-family",
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();
        var services = new ServiceCollection().AddLogging().AddMaxioBilling(configuration);
        services.ConfigureAll<HttpClientFactoryOptions>(o =>
            o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _maxio));
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private record SentRequest(string Uri, string? Authorization, string? Body);

    private class StubHandler : HttpMessageHandler
    {
        private readonly List<(string UriPart, string Body, HttpStatusCode Status, int Times)> _responses = new();

        public List<SentRequest> Requests { get; } = new();

        public void On(string uriPart, string body, HttpStatusCode status = HttpStatusCode.OK, int times = int.MaxValue) =>
            _responses.Add((uriPart, body, status, times));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
            {
                var uri = request.RequestUri!.AbsoluteUri;
                Requests.Add(new SentRequest(uri, request.Headers.Authorization?.ToString(), body));
                var index = _responses.FindIndex(r => uri.Contains(r.UriPart) && r.Times > 0);
                if (index < 0)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
                }
                var match = _responses[index];
                _responses[index] = match with { Times = match.Times - 1 };
                return new HttpResponseMessage(match.Status) { Content = new StringContent(match.Body), RequestMessage = request };
            }
        }
    }
}
