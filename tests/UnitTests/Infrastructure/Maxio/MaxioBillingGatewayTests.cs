using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private readonly MaxioSettings _settings = new()
    {
        ApiKey = "test-key",
        Subdomain = "acme",
        ProductFamilyHandle = "plans"
    };
    private readonly List<(string Method, string Url, string? Authorization, string? Body)> _requests = new();
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    private MaxioBillingGateway CreateGateway()
    {
        var handler = new TransientFailureRetryHandler
        {
            InnerHandler = new StubHandler(async request =>
            {
                _requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                    request.Content is null ? null : await request.Content.ReadAsStringAsync()));
                return _respond(request);
            })
        };
        var validator = new MaxioSettingsValidator();
        var options = new OptionsManager<MaxioSettings>(new OptionsFactory<MaxioSettings>(
            new[]
            {
                new ConfigureOptions<MaxioSettings>(o =>
                {
                    o.ApiKey = _settings.ApiKey;
                    o.Subdomain = _settings.Subdomain;
                    o.ProductFamilyHandle = _settings.ProductFamilyHandle;
                    o.BaseUrl = _settings.BaseUrl;
                })
            },
            Array.Empty<IPostConfigureOptions<MaxioSettings>>(),
            new[] { validator }));
        return new MaxioBillingGateway(new HttpClient(handler), options, new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioBillingGateway>.Instance);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Theory]
    [InlineData(null, "https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%26c")]
    [InlineData("", "https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%26c")]
    [InlineData("http://localhost:1234/maxio", "http://localhost:1234/maxio/customers/lookup.json?reference=a%2Bb%26c")]
    [InlineData("http://localhost:1234/maxio/", "http://localhost:1234/maxio/customers/lookup.json?reference=a%2Bb%26c")]
    public async Task UsesConfiguredAddressAndCredentials(string? baseUrl, string expectedUrl)
    {
        _settings.BaseUrl = baseUrl;

        Assert.Null(await CreateGateway().FindCustomerAsync("a+b&c"));

        var request = Assert.Single(_requests);
        Assert.Equal(expectedUrl, request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData(null, "acme", "plans", null)]
    [InlineData("key", null, "plans", null)]
    [InlineData("key", "evil.example.com/", "plans", null)]
    [InlineData("key", "acme", " ", null)]
    [InlineData("key", "acme", "plans", "not a url")]
    public async Task IsUnavailableGivenInvalidSettings(string? apiKey, string? subdomain, string? family, string? baseUrl)
    {
        _settings.ApiKey = apiKey;
        _settings.Subdomain = subdomain;
        _settings.ProductFamilyHandle = family;
        _settings.BaseUrl = baseUrl;

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerAsync("x"));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task ListsPlansOfConfiguredFamilyAcrossPages()
    {
        static string Product(string handle, string extra = "") =>
            $$$"""{"product":{"id":1,"name":"Plan","handle":{{{handle}}},"price_in_cents":2950,"interval":1,"interval_unit":"month","require_credit_card":true{{{extra}}}}}""";
        _respond = request => Json(request.RequestUri!.AbsolutePath switch
        {
            "/site.json" => """{"site":{"currency":"EUR"}}""",
            "/product_families/handle:plans/products.json" when request.RequestUri.Query.Contains("page=1&") =>
                "[" + string.Join(",", Enumerable.Range(0, 200).Select(i => Product($"\"p{i}\""))) + "]",
            _ => "[" + Product("\"last\"") + "," + Product("null") + "," + Product("\"old\"", ",\"archived_at\":\"2026-01-01T00:00:00Z\"") + "]"
        });

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Equal(new SubscriptionPlan("last", "Plan", null, 29.5m, "EUR", 1, "month", true), plans[^1]);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _respond = request => request.RequestUri!.AbsolutePath == "/site.json"
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : Json("""[{"product":{"id":1,"name":"Plan","handle":"p","price_in_cents":100}}]""");

        Assert.Null(Assert.Single(await CreateGateway().ListPlansAsync()).Currency);
    }

    [Fact]
    public async Task CreatesSubscriptionAsSpecified()
    {
        _respond = _ => Json("""
            {"subscription":{"id":7,"state":"active","reference":"ref","product_price_in_cents":29900,"currency":"USD",
             "next_assessment_at":"2027-01-31T07:44:21+05:00","current_period_ends_at":"2027-01-30T07:44:21+05:00",
             "cancel_at_end_of_period":false,"product":{"id":1,"name":"Pro","handle":"pro","price_in_cents":39900,"interval":1,"interval_unit":"month"}}}
            """, HttpStatusCode.Created);

        var subscription = await CreateGateway().CreateSubscriptionAsync("ref", 5, "pro");

        var request = Assert.Single(_requests);
        Assert.Equal(("POST", "https://acme.chargify.com/subscriptions.json"), (request.Method, request.Url));
        Assert.Equal(
            """{"subscription":{"product_handle":"pro","customer_id":5,"reference":"ref","payment_collection_method":"remittance"}}""",
            request.Body);
        Assert.Equal(299m, subscription.Price); // what the shopper pays, not the plan's current price
        Assert.Equal(DateTimeOffset.Parse("2027-01-31T07:44:21+05:00"), subscription.NextBillingDate);
    }

    [Fact]
    public async Task CreatesCustomerAsSpecified()
    {
        _respond = _ => Json("""{"customer":{"id":9}}""", HttpStatusCode.Created);

        Assert.Equal(9, await CreateGateway().CreateCustomerAsync("ref", new Shopper("jo@example.com", "jo@home.example")));

        Assert.Equal(
            """{"customer":{"first_name":"jo","last_name":"Shopper","email":"jo@home.example","reference":"ref"}}""",
            Assert.Single(_requests).Body);
    }

    [Theory]
    [InlineData("canceled", "false")]
    [InlineData("active", "true")]
    public async Task HasNoNextBillingDateWhenNothingWillBeBilled(string state, string cancelAtEndOfPeriod)
    {
        _respond = _ => Json($$$"""
            [{"subscription":{"id":7,"state":"{{{state}}}","next_assessment_at":"2027-01-31T07:44:21+05:00",
              "cancel_at_end_of_period":{{{cancelAtEndOfPeriod}}},"product":null}}]
            """);

        Assert.Null(Assert.Single(await CreateGateway().ListSubscriptionsAsync(1)).NextBillingDate);
    }

    [Theory]
    [InlineData("""{"errors":["A.","B."]}""", "A. B.")]
    [InlineData("""{"errors":{"customer":"A."}}""", "customer: A.")]
    [InlineData("<html>", "The billing system rejected the request.")]
    public async Task ReportsRejection(string body, string expectedMessage)
    {
        _respond = _ => Json(body, HttpStatusCode.UnprocessableEntity);

        var ex = await Assert.ThrowsAsync<BillingRejectedException>(() => CreateGateway().CreateSubscriptionAsync("r", 1, "p"));
        Assert.Equal(expectedMessage, ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 3)]
    [InlineData(HttpStatusCode.TooManyRequests, 3)]
    public async Task RetriesOnlyTransientFailuresOfReads(HttpStatusCode statusCode, int expectedRequests)
    {
        _respond = _ => new HttpResponseMessage(statusCode);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerAsync("x"));
        Assert.Equal(expectedRequests, _requests.Count);
    }

    [Fact]
    public async Task DoesNotRetryWrites()
    {
        _respond = _ => throw new HttpRequestException("connection reset");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().CreateSubscriptionAsync("r", 1, "p"));
        Assert.Single(_requests);
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _respond;

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _respond(request);
    }
}
