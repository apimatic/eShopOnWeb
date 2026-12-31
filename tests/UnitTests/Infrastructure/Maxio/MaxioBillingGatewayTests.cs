using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private const string Site = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";
    private const string Subscription = """
        {"subscription":{"id":5,"reference":"r","state":"active","product_price_in_cents":2950,"currency":"EUR",
         "next_assessment_at":"2027-01-31T16:44:21+05:00","cancel_at_end_of_period":false,
         "product":{"handle":"pro","name":"Pro","price_in_cents":9900,"interval":1,"interval_unit":"month"}}}
        """;

    private readonly List<(string Method, string Url, string? Authorization, string Body)> _requests = new();
    private readonly Dictionary<string, string?> _configuration = new()
    {
        ["Maxio:ApiKey"] = "key",
        ["Maxio:Subdomain"] = "acme",
        ["Maxio:ProductFamilyHandle"] = "fam"
    };

    private ISubscriptionBillingGateway CreateGateway(Func<HttpRequestMessage, (int Status, string Body)> respond)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(_configuration).Build());
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(async request =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            _requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            var (status, content) = respond(request);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        })));
        return services.BuildServiceProvider().GetRequiredService<ISubscriptionBillingGateway>();
    }

    [Fact]
    public async Task DerivesAddressFromSubdomainAndAuthenticatesWithApiKey()
    {
        await CreateGateway(_ => (404, "")).FindCustomerIdAsync("eshoponweb:a+b@c.d");

        var request = Assert.Single(_requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshoponweb%3Aa%2Bb%40c.d", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:1234/proxy/maxio")]
    [InlineData("http://localhost:1234/proxy/maxio/")]
    public async Task UsesBaseUrlInsteadOfSubdomainWhenSet(string baseUrl)
    {
        _configuration["Maxio:BaseUrl"] = baseUrl;

        await CreateGateway(_ => (404, "")).FindCustomerIdAsync("x");

        Assert.Equal("http://localhost:1234/proxy/maxio/customers/lookup.json?reference=x", Assert.Single(_requests).Url);
    }

    [Theory]
    [InlineData("Maxio:ApiKey", "")]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:Subdomain", "")]
    [InlineData("Maxio:Subdomain", "evil.example.com/")]
    [InlineData("Maxio:BaseUrl", "not a url")]
    public void ReportsInvalidConfigurationAsUnavailable(string key, string value)
    {
        _configuration[key] = value;

        Assert.Throws<BillingUnavailableException>(() => CreateGateway(_ => (200, "{}")));
    }

    [Fact]
    public async Task ListsPlansOfConfiguredFamilyAcrossPagesAndCachesThem()
    {
        var firstPage = "[" + string.Join(",", Enumerable.Range(0, 200).Select(i => $$$"""{"product":{"handle":"p{{{i}}}","name":"P","price_in_cents":{{{i + 5000}}}}}""")) + "]";
        const string secondPage = """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":2950,"interval":1,"interval_unit":"month","require_credit_card":true}},
             {"product":{"handle":null,"name":"No handle"}},
             {"product":{"handle":"old","name":"Old","archived_at":"2026-01-01T00:00:00Z"}}]
            """;
        var gateway = CreateGateway(r => (200, r.RequestUri!.AbsolutePath == "/site.json" ? Site : r.RequestUri.Query.Contains("page=1&") ? firstPage : secondPage));

        var plans = await gateway.ListPlansAsync();
        await gateway.ListPlansAsync();

        Assert.Equal(201, plans.Count);
        var plan = plans[0];
        Assert.Equal(("pro", 29.50m, "EUR", "month", true), (plan.Handle, plan.Price, plan.Currency, plan.IntervalUnit, plan.RequiresPaymentMethod));
        Assert.Equal(3, _requests.Count);
        Assert.Contains("/product_families/handle:fam/products.json?", _requests[1].Url);
    }

    [Fact]
    public async Task UnknownProductFamilyIsAConfigurationProblem()
    {
        var gateway = CreateGateway(r => r.RequestUri!.AbsolutePath == "/site.json" ? (200, Site) : (404, ""));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.ListPlansAsync());
    }

    [Theory]
    [InlineData("true", "remittance")]
    [InlineData("false", "invoice")]
    public async Task CreatesInvoicedSubscription(string relationshipInvoicing, string collectionMethod)
    {
        var gateway = CreateGateway(r => r.RequestUri!.AbsolutePath == "/site.json" ? (200, Site.Replace("true", relationshipInvoicing)) : (201, Subscription));

        var subscription = await gateway.CreateSubscriptionAsync(7, "pro", "r");

        Assert.Equal($$$"""{"subscription":{"customer_id":7,"product_handle":"pro","reference":"r","payment_collection_method":"{{{collectionMethod}}}"}}""", _requests[^1].Body);
        Assert.Equal(29.50m, subscription.Price); // the subscribed price, not the plan's current one
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 11, 44, 21, TimeSpan.Zero), subscription.NextBillingDate);
    }

    [Fact]
    public async Task CreatesCustomerWithReference()
    {
        var gateway = CreateGateway(_ => (201, """{"customer":{"id":12}}"""));

        Assert.Equal(12, await gateway.CreateCustomerAsync(new Subscriber("Jo@example.com", "Jo@example.com")));
        Assert.Equal("""{"customer":{"first_name":"Jo","last_name":"eShopOnWeb","email":"Jo@example.com","reference":"eshoponweb:jo@example.com"}}""", _requests[0].Body);
    }

    [Fact]
    public async Task ValidationErrorIsARejectionThatDoesNotLeakDetails()
    {
        var gateway = CreateGateway(_ => (422, """{"errors":["Your trial has ended, please contact sales."]}"""));

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => gateway.CreateCustomerAsync(new Subscriber("a", "a@b.c")));
        Assert.DoesNotContain("trial", exception.Message);
        Assert.Single(_requests);
    }

    [Fact]
    public async Task RetriesServerErrors()
    {
        var gateway = CreateGateway(_ => _requests.Count < 3 ? (503, "") : (200, """{"customer":{"id":12}}"""));

        Assert.Equal(12, await gateway.FindCustomerIdAsync("x"));
    }

    [Theory]
    [InlineData(500, 3)]
    [InlineData(401, 1)]
    [InlineData(429, 1)]
    public async Task ReportsPersistentFailuresAsUnavailable(int status, int expectedRequests)
    {
        var gateway = CreateGateway(_ => (status, "<html>"));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.FindCustomerIdAsync("x"));
        Assert.Equal(expectedRequests, _requests.Count);
    }

    [Theory]
    [InlineData("<html>")]
    [InlineData("{}")]
    public async Task ReportsUnexpectedResponsesAsUnavailable(string body)
    {
        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway(_ => (200, body)).FindCustomerIdAsync("x"));
    }

    private class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
