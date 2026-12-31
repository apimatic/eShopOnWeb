using System.Net;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

// Response bodies are trimmed from real sandbox responses.
public class MaxioBillingGatewayTests
{
    private const string SubscriptionJson = """
        {"subscription":{"id":95961780,"state":"active","reference":"r:pro:1","product_price_in_cents":29900,
          "currency":"USD","payment_collection_method":"remittance","cancel_at_end_of_period":false,
          "next_assessment_at":"2027-02-01T01:45:27+05:00","customer":{"id":7,"reference":"r"},
          "product":{"name":"Pro Plan","handle":"eshop-pro","interval":1,"interval_unit":"month",
                     "product_family":{"handle":"plans"}}}}
        """;

    private static MaxioSettings Settings() =>
        new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "plans" };

    private static MaxioBillingGateway Gateway(StubHttpHandler handler, MaxioSettings? settings = null)
    {
        settings ??= Settings();
        var client = new HttpClient(handler);
        if (settings.Problems().Count == 0)
        {
            client.BaseAddress = settings.ResolveBaseAddress();
        }

        return new MaxioBillingGateway(client, Options.Create(settings), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioBillingGateway>.Instance);
    }

    [Fact]
    public async Task CreatesAnInvoicedSubscriptionForTheCustomer()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(SubscriptionJson, HttpStatusCode.Created));

        var subscription = await Gateway(handler).CreateSubscriptionAsync(7, "eshop-pro", "r:pro:1");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.chargify.com/subscriptions.json", request.Url);
        var sent = JsonDocument.Parse(request.Body!).RootElement.GetProperty("subscription");
        Assert.Equal("eshop-pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal(7, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("r:pro:1", sent.GetProperty("reference").GetString());
        Assert.Equal("remittance", sent.GetProperty("payment_collection_method").GetString());

        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal("eshop-pro", subscription.PlanHandle);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 1, 45, 27, TimeSpan.FromHours(5)), subscription.NextBillingDate);
    }

    [Fact]
    public async Task ReadsEveryPageOfPlansAndSkipsArchivedOnes()
    {
        static string Product(int number, DateTime? archivedAt = null) => JsonSerializer.Serialize(new
        {
            product = new { handle = $"plan-{number}", name = "Plan", price_in_cents = 100, archived_at = archivedAt }
        });

        var firstPage = "[" + string.Join(",", Enumerable.Range(1, 200).Select(i => Product(i))) + "]";
        var secondPage = "[" + Product(201) + "," + Product(202, new DateTime(2026, 1, 1)) + "]";
        var handler = new StubHttpHandler(request => StubHttpHandler.Json(request.RequestUri!.PathAndQuery switch
        {
            "/site.json" => """{"site":{"currency":"EUR"}}""",
            var path when path.Contains("page=1&") => firstPage,
            _ => secondPage
        }));

        var plans = await Gateway(handler).ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.All(plans, p => Assert.Equal("EUR", p.Currency));
        Assert.Contains("https://acme.chargify.com/product_families/handle:plans/products.json?page=2&per_page=200",
            handler.Requests.Select(r => r.Url));
    }

    [Fact]
    public async Task ListsOnlySubscriptionsFromTheConfiguredFamily()
    {
        var other = SubscriptionJson.Replace("\"handle\":\"plans\"", "\"handle\":\"something-else\"");
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json($"[{SubscriptionJson},{other}]"));

        var subscriptions = await Gateway(handler).ListSubscriptionsAsync(7);

        Assert.Single(subscriptions);
    }

    [Fact]
    public async Task TreatsAMissingCustomerAsAnAnswer()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var customer = await Gateway(handler).FindCustomerByReferenceAsync("eshoponweb:a+b@example.com");

        Assert.Null(customer);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshoponweb%3Aa%2Bb%40example.com",
            Assert.Single(handler.Requests).Url);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique."]}""", "Reference: must be unique.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task PassesOnValidationErrors(string body, string expected)
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(body, HttpStatusCode.UnprocessableEntity));

        var exception = await Assert.ThrowsAsync<BillingRequestRejectedException>(
            () => Gateway(handler).CreateSubscriptionAsync(7, "eshop-pro", "r"));

        Assert.Equal(expected, Assert.Single(exception.Errors));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(BillingGatewayException))]
    [InlineData(HttpStatusCode.NotFound, typeof(BillingGatewayException))]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(BillingUnavailableException))]
    [InlineData(HttpStatusCode.InternalServerError, typeof(BillingUnavailableException))]
    public async Task TranslatesFailureStatuses(HttpStatusCode status, Type expected)
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(status));

        await Assert.ThrowsAsync(expected, () => Gateway(handler).ListSubscriptionsAsync(7));
    }

    [Fact]
    public async Task TreatsNetworkFailuresAndTimeoutsAsUnavailable()
    {
        var unreachable = new StubHttpHandler(_ => throw new HttpRequestException("no route"));
        var slow = new StubHttpHandler(_ => throw new TaskCanceledException("timed out"));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway(unreachable).ListSubscriptionsAsync(7));
        await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway(slow).ListSubscriptionsAsync(7));
    }

    [Fact]
    public async Task MakesNoCallWhenNotConfigured()
    {
        var handler = new StubHttpHandler(_ => throw new InvalidOperationException("should not be called"));

        await Assert.ThrowsAsync<BillingNotConfiguredException>(
            () => Gateway(handler, new MaxioSettings()).ListPlansAsync());

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com/")]
    [InlineData("https://acme.ebilling.maxio.com", "https://acme.ebilling.maxio.com/")]
    [InlineData("http://localhost:9000/proxy/maxio", "http://localhost:9000/proxy/maxio/")]
    public void UsesTheBaseUrlOverrideWhenSet(string? baseUrl, string expected)
    {
        var settings = Settings();
        settings.BaseUrl = baseUrl;

        Assert.Empty(settings.Problems());
        Assert.Equal(expected, settings.ResolveBaseAddress().AbsoluteUri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("evil.example.com/")]
    [InlineData("a@b")]
    public void RefusesASubdomainThatIsNotASingleHostLabel(string? subdomain)
    {
        var settings = Settings();
        settings.Subdomain = subdomain;

        Assert.Single(settings.Problems());
    }
}
