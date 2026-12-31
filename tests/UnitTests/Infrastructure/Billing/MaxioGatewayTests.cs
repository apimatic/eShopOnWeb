using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

/// <summary>
/// Exercises the registered gateway against a stub transport, checking requests against the specification.
/// </summary>
public class MaxioGatewayTests
{
    private const string Site = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";

    private readonly List<(string Method, string Url, string? Body, string? Authorization)> _requests = new();

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamilyOnTheSubdomain()
    {
        var gateway = Gateway(request => request.RequestUri!.AbsolutePath.EndsWith("site.json")
            ? Json(Site)
            : Json("""
                [{"product":{"id":1,"handle":"b","name":"B","price_in_cents":2000,"interval":1,"interval_unit":"month","require_credit_card":false}},
                 {"product":{"id":2,"handle":"a","name":"A","price_in_cents":1000,"interval":1,"interval_unit":"month","require_credit_card":true}},
                 {"product":{"id":3,"handle":"old","name":"Old","price_in_cents":1,"interval":1,"archived_at":"2024-01-01T00:00:00Z"}}]
                """));

        var plans = await gateway.ListPlansAsync();

        Assert.Equal(new[] { "a", "b" }, plans.Select(p => p.Handle));
        Assert.Equal("EUR", plans[0].Currency);
        Assert.True(plans[0].RequiresPaymentMethod);
        Assert.Contains(_requests, r => r.Url ==
            "https://my-site.chargify.com/product_families/handle:my-family/products.json?page=1&per_page=200");
        Assert.All(_requests, r => Assert.Equal(
            "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), r.Authorization));
    }

    [Fact]
    public async Task UsesTheBaseUrlVerbatimWhenSet()
    {
        var gateway = Gateway(_ => new HttpResponseMessage(HttpStatusCode.NotFound), baseUrl: "http://localhost:9999/maxio");

        Assert.Null(await gateway.FindCustomerAsync("a+b@example.com"));

        Assert.Equal("http://localhost:9999/maxio/customers/lookup.json?reference=a%2Bb%40example.com", _requests.Single().Url);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesInvoiceBilledSubscriptions(bool relationshipInvoicing, string collectionMethod)
    {
        var gateway = Gateway(request => request.Method == HttpMethod.Get
            ? Json("{\"site\":{\"relationship_invoicing_enabled\":" + (relationshipInvoicing ? "true}}" : "false}}"))
            : Json("""
                {"subscription":{"id":5,"state":"active","product_price_in_cents":29900,"currency":"USD",
                  "next_assessment_at":"2027-02-01T00:00:00+05:00","product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
                """, HttpStatusCode.Created));

        var subscription = await gateway.CreateSubscriptionAsync(new NewSubscription(7, "pro", "ref:pro:0"));

        var post = _requests.Single(r => r.Method == "POST");
        Assert.Equal("https://my-site.chargify.com/subscriptions.json", post.Url);
        Assert.Equal("""{"subscription":{"product_handle":"pro","customer_id":7,"reference":"ref:pro:0","payment_collection_method":"METHOD"}}"""
            .Replace("METHOD", collectionMethod), post.Body);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.FromHours(5)), subscription.NextBillingAt);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique."]}""", "Reference: must be unique.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReportsValidationErrors(string body, string expected)
    {
        var gateway = Gateway(_ => Json(body, HttpStatusCode.UnprocessableEntity));

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() =>
            gateway.CreateCustomerAsync(new Subscriber("r", "e@example.com", "f", "l")));

        Assert.Equal(expected, Assert.Single(exception.Errors));
        Assert.Single(_requests);
    }

    [Fact]
    public async Task RetriesReadsButNotWrites()
    {
        var gateway = Gateway(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.ListSubscriptionsAsync(7));
        Assert.Equal(3, _requests.Count);

        _requests.Clear();
        await Assert.ThrowsAsync<BillingUnavailableException>(() =>
            gateway.CreateCustomerAsync(new Subscriber("r", "e@example.com", "f", "l")));
        Assert.Single(_requests);
    }

    [Fact]
    public async Task ReportsMissingConfigurationWithoutCallingOut()
    {
        var gateway = Gateway(_ => Json("{}"), apiKey: "");

        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => gateway.ListPlansAsync());
        Assert.Empty(_requests);
    }

    private IBillingGateway Gateway(Func<HttpRequestMessage, HttpResponseMessage> respond, string? baseUrl = null,
        string apiKey = "test-key")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = apiKey,
            ["Maxio:Subdomain"] = "my-site",
            ["Maxio:ProductFamilyHandle"] = "my-family",
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(configuration);
        services.AddTransient(_ => new MaxioRetryHandler(TimeSpan.Zero));
        services.AddHttpClient(nameof(MaxioApiClient))
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(async request =>
            {
                _requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri,
                    request.Content is null ? null : await request.Content.ReadAsStringAsync(),
                    request.Headers.Authorization?.ToString()));
                return respond(request);
            }));

        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<IBillingGateway>();
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _send;

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) => _send = send;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _send(request);
    }
}
