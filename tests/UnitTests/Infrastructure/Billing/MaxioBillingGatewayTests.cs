using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string RemittanceSite = """{"site":{"currency":"USD","relationship_invoicing_enabled":true}}""";

    private readonly List<(HttpMethod Method, string Uri, string? Authorization, string? Body)> _requests = new();
    private readonly MaxioSettings _settings = new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "my-family" };

    private MaxioBillingGateway CreateGateway(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> respond)
    {
        var handler = new MaxioRetryHandler
        {
            InnerHandler = new StubHandler(async request =>
            {
                _requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                    request.Content is null ? null : await request.Content.ReadAsStringAsync()));
                var (status, body) = respond(request);
                return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = request };
            })
        };
        return new MaxioBillingGateway(new HttpClient(handler), Options.Create(_settings),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBillingGateway>.Instance);
    }

    private static string Subscription(string state, bool cancelAtEndOfPeriod = false) =>
        $$$"""
        {"subscription":{"id":7,"state":"{{{state}}}","reference":"r","currency":"EUR","product_price_in_cents":29900,
          "next_assessment_at":"2027-02-01T01:54:24+05:00","current_period_ends_at":"2027-02-01T01:54:24+05:00",
          "cancel_at_end_of_period":{{{(cancelAtEndOfPeriod ? "true" : "false")}}},"created_at":"2027-01-01T01:54:24+05:00",
          "product":{"id":1,"name":"Pro Plan","handle":"pro","price_in_cents":39900,"interval":1,"interval_unit":"month"} } }
        """;

    [Theory]
    [InlineData(null, "https://acme.chargify.com/site.json")]
    [InlineData("", "https://acme.chargify.com/site.json")]
    [InlineData("https://acme.ebilling.maxio.com", "https://acme.ebilling.maxio.com/site.json")]
    [InlineData("http://localhost:1234/some/path/", "http://localhost:1234/some/path/site.json")]
    public async Task UsesConfiguredBaseAddressAndBasicAuthentication(string? baseUrl, string expected)
    {
        _settings.BaseUrl = baseUrl;
        var gateway = CreateGateway(r => (HttpStatusCode.OK, r.RequestUri!.AbsolutePath.EndsWith("/site.json") ? RemittanceSite : "[]"));

        await gateway.ListPlansAsync();

        Assert.Equal(expected, _requests[0].Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), _requests[0].Authorization);
    }

    [Fact]
    public async Task ListsAllPagesOfActivePlansInTheFamily()
    {
        var firstPage = "[" + string.Join(",", Enumerable.Range(1, 200).Select(i =>
            $$$"""{"product":{"name":"P{{{i}}}","handle":"p{{{i}}}","price_in_cents":1050,"interval":3,"interval_unit":"month","require_credit_card":false}}""")) + "]";
        const string secondPage = """
            [{"product":{"name":"Card","handle":"card","price_in_cents":0,"interval":1,"interval_unit":"month","require_credit_card":true}},
             {"product":{"name":"Old","handle":"old","price_in_cents":1,"interval":1,"interval_unit":"month","archived_at":"2026-01-01T00:00:00Z"}},
             {"product":{"name":"No handle","handle":null,"price_in_cents":1,"interval":1,"interval_unit":"month"}}]
            """;
        var gateway = CreateGateway(r => (HttpStatusCode.OK,
            r.RequestUri!.AbsolutePath == "/site.json" ? RemittanceSite : r.RequestUri.Query.Contains("page=1&") ? firstPage : secondPage));

        var plans = await gateway.ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Contains(_requests, r => r.Uri == "https://acme.chargify.com/product_families/handle:my-family/products.json?page=2&per_page=200");
        Assert.True(plans[0].RequiresPaymentMethod);
        Assert.Equal((10.50m, "USD", 3), (plans[1].Price, plans[1].Currency, plans[1].BillingInterval));
    }

    [Theory]
    [InlineData("true", "remittance")]
    [InlineData("false", "invoice")]
    public async Task CreatesSubscriptionInvoicedPerSiteArchitecture(string relationshipInvoicing, string expectedMethod)
    {
        var gateway = CreateGateway(r => r.Method == HttpMethod.Post
            ? (HttpStatusCode.Created, Subscription("active"))
            : (HttpStatusCode.OK, RemittanceSite.Replace("true", relationshipInvoicing)));

        var subscription = await gateway.CreateSubscriptionAsync(5, "pro", "ref-1");

        var body = JsonDocument.Parse(_requests.Last().Body!).RootElement.GetProperty("subscription");
        Assert.Equal(5, body.GetProperty("customer_id").GetInt64());
        Assert.Equal("pro", body.GetProperty("product_handle").GetString());
        Assert.Equal("ref-1", body.GetProperty("reference").GetString());
        Assert.Equal(expectedMethod, body.GetProperty("payment_collection_method").GetString());

        Assert.Equal((299m, "EUR", "active", true), (subscription.Price, subscription.Currency, subscription.State, subscription.IsCurrent));
        Assert.Equal(DateTimeOffset.Parse("2027-02-01T01:54:24+05:00"), subscription.NextBillingAt);
    }

    [Theory]
    [InlineData("past_due", false, true, true)]
    [InlineData("active", true, true, false)]
    [InlineData("on_hold", false, true, false)]
    [InlineData("canceled", false, false, false)]
    [InlineData("expired", false, false, false)]
    public async Task ReportsNextBillingOnlyWhenOneIsDue(string state, bool cancelAtEnd, bool isCurrent, bool hasNextBilling)
    {
        var gateway = CreateGateway(_ => (HttpStatusCode.OK, Subscription(state, cancelAtEnd)));

        var subscription = await gateway.FindSubscriptionAsync("r");

        Assert.Equal(isCurrent, subscription!.IsCurrent);
        Assert.Equal(hasNextBilling, subscription.NextBillingAt.HasValue);
    }

    [Fact]
    public async Task ReturnsNullWhenLookupFindsNothing()
    {
        var gateway = CreateGateway(_ => (HttpStatusCode.NotFound, ""));

        Assert.Null(await gateway.FindCustomerIdAsync("a+b@c"));
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%40c", _requests.Single().Uri);
    }

    [Theory]
    [InlineData("Reference: must be unique - that value has been taken.", true)]
    [InlineData("Last name: cannot be blank.", false)]
    public async Task ReportsValidationErrors(string error, bool isReferenceTaken)
    {
        var gateway = CreateGateway(_ => (HttpStatusCode.UnprocessableEntity, JsonSerializer.Serialize(new { errors = new[] { error } })));

        var ex = await Assert.ThrowsAsync<BillingRejectedException>(() => gateway.CreateCustomerAsync(new NewBillingCustomer("r", "f", "l", "e")));

        Assert.Equal(error, ex.Message);
        Assert.Equal(isReferenceTaken, ex.IsReferenceTaken);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.", 1)]
    [InlineData(HttpStatusCode.TooManyRequests, "", 1)]
    [InlineData(HttpStatusCode.BadGateway, "<html>", 3)]
    [InlineData(HttpStatusCode.OK, "<html>", 1)]
    public async Task ReportsUnavailableAndRetriesReadsOnServerErrorsOnly(HttpStatusCode status, string body, int expectedRequests)
    {
        var gateway = CreateGateway(_ => (status, body));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.FindCustomerIdAsync("r"));

        Assert.Equal(expectedRequests, _requests.Count);
    }

    [Fact]
    public async Task NeverRepeatsAWrite()
    {
        var gateway = CreateGateway(_ => (HttpStatusCode.BadGateway, ""));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.CreateCustomerAsync(new NewBillingCustomer("r", "f", "l", "e")));

        Assert.Single(_requests);
    }

    [Theory]
    [InlineData("key", "acme", "family", null, true)]
    [InlineData("key", null, "family", "https://billing.example.com", true)]
    [InlineData(null, "acme", "family", null, false)]
    [InlineData("key", null, "family", null, false)]
    [InlineData("key", "evil.example.com/", "family", null, false)]
    [InlineData("key", "acme", null, null, false)]
    [InlineData("key", "acme", "family", "not a url", false)]
    public void ValidatesSettings(string? apiKey, string? subdomain, string? family, string? baseUrl, bool isValid)
    {
        var settings = new MaxioSettings { ApiKey = apiKey, Subdomain = subdomain, ProductFamilyHandle = family, BaseUrl = baseUrl };

        Assert.Equal(isValid, new MaxioSettingsValidator().Validate(null, settings).Succeeded);
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _respond;

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _respond(request);
    }
}
