using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly List<(HttpMethod Method, Uri Uri, string? Authorization, string? Body)> _requests = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "some-site",
        ["Maxio:ProductFamilyHandle"] = "some-family"
    };

    private IBillingGateway CreateGateway(Func<HttpRequestMessage, (HttpStatusCode, string)> respond)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSubscriptionBilling(new ConfigurationBuilder().AddInMemoryCollection(_settings).Build());
        services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(async request =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            _requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            var (status, json) = respond(request);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        })));
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private static string SubscriptionsPage(int firstId, int count)
        => JsonSerializer.Serialize(Enumerable.Range(firstId, count).Select(id => new { subscription = new { id, state = "active" } }));

    [Fact]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var gateway = CreateGateway(request => request.RequestUri!.AbsolutePath == "/site.json"
            ? (HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""")
            : (HttpStatusCode.OK, """
                [{"product":{"handle":"big","name":"Big","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":true,"archived_at":null}},
                 {"product":{"handle":"small","name":"Small","price_in_cents":2950,"interval":3,"interval_unit":"month","require_credit_card":false}},
                 {"product":{"handle":null,"name":"Cannot be referred to","price_in_cents":1}},
                 {"product":{"handle":"old","name":"Old","price_in_cents":1,"archived_at":"2026-01-01T00:00:00-05:00"}}]
                """));

        var plans = await gateway.ListPlansAsync();

        Assert.Equal(new[] { "small", "big" }, plans.Select(p => p.Handle));
        Assert.Equal(29.50m, plans[0].Price);
        Assert.Equal("EUR", plans[0].Currency);
        Assert.Equal(3, plans[0].Interval);
        Assert.True(plans[1].RequiresPaymentMethod);
        Assert.StartsWith("https://some-site.chargify.com/product_families/handle:some-family/products.json", _requests[0].Uri.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), _requests[0].Authorization);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        var gateway = CreateGateway(request => request.RequestUri!.AbsolutePath == "/site.json"
            ? (HttpStatusCode.Forbidden, "")
            : (HttpStatusCode.OK, """[{"product":{"handle":"a","price_in_cents":100}}]"""));

        Assert.Null(Assert.Single(await gateway.ListPlansAsync()).Currency);
    }

    [Theory]
    [InlineData("http://localhost:9999", "http://localhost:9999/customers/lookup.json")]
    [InlineData("https://proxy.example.com/maxio/v1", "https://proxy.example.com/maxio/v1/customers/lookup.json")]
    [InlineData("https://proxy.example.com/maxio/v1/", "https://proxy.example.com/maxio/v1/customers/lookup.json")]
    public async Task UsesBaseUrlInsteadOfSubdomainWhenSet(string baseUrl, string expected)
    {
        _settings["Maxio:BaseUrl"] = baseUrl;
        var gateway = CreateGateway(_ => (HttpStatusCode.NotFound, ""));

        Assert.Null(await gateway.FindCustomerAsync("a&b"));

        var uri = Assert.Single(_requests).Uri;
        Assert.Equal(expected, uri.GetLeftPart(UriPartial.Path));
        Assert.Equal("?reference=a%26b", uri.Query);
    }

    [Theory]
    [InlineData("Maxio:ApiKey", "")]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:Subdomain", "")]
    [InlineData("Maxio:Subdomain", "evil.example.com/")]
    [InlineData("Maxio:BaseUrl", "not a url")]
    public void ReportsUnavailableWhenMisconfigured(string key, string value)
    {
        _settings[key] = value;

        Assert.Throws<BillingUnavailableException>(() => CreateGateway(_ => (HttpStatusCode.OK, "")));
    }

    [Fact]
    public async Task ReadsAllPagesOfSubscriptions()
    {
        var gateway = CreateGateway(request => (HttpStatusCode.OK,
            request.RequestUri!.Query.Contains("page=1") ? SubscriptionsPage(1, 20) : SubscriptionsPage(21, 2)));

        Assert.Equal(22, (await gateway.ListSubscriptionsAsync(1)).Count);
    }

    [Fact]
    public async Task StopsReadingWhenServerIgnoresPaging()
    {
        var gateway = CreateGateway(_ => (HttpStatusCode.OK, SubscriptionsPage(1, 20)));

        Assert.Equal(20, (await gateway.ListSubscriptionsAsync(1)).Count);
        Assert.Equal(2, _requests.Count);
    }

    [Fact]
    public async Task CreatesInvoicedSubscription()
    {
        var gateway = CreateGateway(_ => (HttpStatusCode.Created, """
            {"subscription":{"id":5,"state":"active","reference":"ref","currency":"USD","product_price_in_cents":29900,
             "next_assessment_at":"2027-02-01T02:33:52+05:00","product":{"handle":"big","name":"Big","price_in_cents":39900,"interval":1,"interval_unit":"month"}}}
            """));

        var subscription = await gateway.CreateSubscriptionAsync(42, "big", "ref");

        Assert.Equal(299m, subscription.Price);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 21, 33, 52, TimeSpan.Zero), subscription.NextBillingDate);
        Assert.Equal("""{"subscription":{"customer_id":42,"product_handle":"big","reference":"ref","payment_collection_method":"remittance"}}""",
            Assert.Single(_requests).Body);
    }

    [Fact]
    public async Task CreatesCustomerWithReference()
    {
        var gateway = CreateGateway(_ => (HttpStatusCode.Created, """{"customer":{"id":42}}"""));
        var subscriber = new Subscriber("jo@example.com", "jo@new.example.com");

        Assert.Equal(42, await gateway.CreateCustomerAsync(subscriber));

        using var body = JsonDocument.Parse(Assert.Single(_requests).Body!);
        var customer = body.RootElement.GetProperty("customer");
        Assert.Equal("jo", customer.GetProperty("first_name").GetString());
        Assert.False(string.IsNullOrEmpty(customer.GetProperty("last_name").GetString()));
        Assert.Equal("jo@new.example.com", customer.GetProperty("email").GetString());
        Assert.Equal(subscriber.BillingReference, customer.GetProperty("reference").GetString());
    }

    [Theory]
    [InlineData("""{"errors":["One.","Two."]}""", "One. Two.")]
    [InlineData("""{"errors":{"customer":"Three."}}""", "Three.")]
    [InlineData("<html>", "The billing system refused the request.")]
    public async Task PassesOnReasonsForRefusal(string body, string expected)
    {
        var gateway = CreateGateway(_ => (HttpStatusCode.UnprocessableEntity, body));

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => gateway.CreateSubscriptionAsync(1, "a", "b"));

        Assert.Equal(expected, exception.Message);
    }

    [Fact]
    public async Task RetriesFailedReads()
    {
        var gateway = CreateGateway(_ => _requests.Count < 3 ? (HttpStatusCode.BadGateway, "") : (HttpStatusCode.OK, """{"customer":{"id":42}}"""));

        Assert.Equal(42, await gateway.FindCustomerAsync("ref"));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task NeverRepeatsFailedWrites(HttpStatusCode status)
    {
        var gateway = CreateGateway(_ => (status, ""));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.CreateSubscriptionAsync(1, "a", "b"));

        Assert.Single(_requests);
    }

    private class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
