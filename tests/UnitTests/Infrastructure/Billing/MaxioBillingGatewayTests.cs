using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string SITE = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";
    private const string SUBSCRIPTION = """
        {"subscription":{"id":5,"state":"active","reference":"r","product_price_in_cents":29900,"currency":"USD",
        "next_assessment_at":"2027-01-31T11:44:59+05:00","product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":100}}}
        """;

    private readonly StubHandler _maxio = new();

    [Fact]
    public async Task SendsBasicAuthToHostDerivedFromSubdomain()
    {
        _maxio.Respond = _ => (HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerAsync("a b&c"));

        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=a%20b%26c", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:1234/maxio")]
    [InlineData("http://localhost:1234/maxio/")]
    public async Task UsesBaseUrlInsteadOfSubdomainWhenSet(string baseUrl)
    {
        _maxio.Respond = _ => (HttpStatusCode.NotFound, "");

        await CreateGateway(("Maxio:BaseUrl", baseUrl), ("Maxio:Subdomain", null)).FindSubscriptionAsync("r");

        Assert.Equal("http://localhost:1234/maxio/subscriptions/lookup.json?reference=r", _maxio.Requests.Single().Url);
    }

    [Theory]
    [InlineData("Maxio:ApiKey", null)]
    [InlineData("Maxio:ProductFamilyHandle", " ")]
    [InlineData("Maxio:Subdomain", null)]
    [InlineData("Maxio:Subdomain", "evil.example/")]
    [InlineData("Maxio:BaseUrl", "not a url")]
    public void RejectsInvalidSettings(string key, string? value)
    {
        Assert.Throws<OptionsValidationException>(() => CreateGateway((key, value)));
    }

    [Fact]
    public async Task ListsPlansOfConfiguredFamilyAcrossPages()
    {
        var fullPage = string.Join(",", Enumerable.Range(1, 200).Select(i => Product(i, $"\"p{i}\"")));
        _maxio.Respond = url => url.Contains("/site.json") ? (HttpStatusCode.OK, SITE)
            : url.Contains("page=1&") ? (HttpStatusCode.OK, $"[{fullPage}]")
            : (HttpStatusCode.OK, $"[{Product(201, "\"last\"")},{Product(202, "null")},{Product(203, "\"old\"", "\"2026-01-01T00:00:00Z\"")}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.Equal("last", plans[^1].Handle);
        Assert.Equal(29m, plans[^1].Price);
        Assert.Equal("EUR", plans[^1].Currency);
        Assert.StartsWith("https://acme.chargify.com/product_families/handle:family/products.json?page=1", _maxio.Requests[0].Url);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Respond = url => url.Contains("/site.json") ? (HttpStatusCode.Forbidden, "") : (HttpStatusCode.OK, $"[{Product(1, "\"p\"")}]");

        Assert.Null((await CreateGateway().ListPlansAsync()).Single().Currency);
    }

    [Theory]
    [InlineData("true", "remittance")]
    [InlineData("false", "invoice")]
    public async Task CreatesInvoicedSubscription(string relationshipInvoicing, string expectedMethod)
    {
        _maxio.Respond = url => url.Contains("/site.json")
            ? (HttpStatusCode.OK, $$$"""{"site":{"relationship_invoicing_enabled":{{{relationshipInvoicing}}}}}""")
            : (HttpStatusCode.Created, SUBSCRIPTION);

        var subscription = await CreateGateway().CreateSubscriptionAsync("r", 7, "pro");

        Assert.Equal(
            $$$"""{"subscription":{"product_handle":"pro","customer_id":7,"reference":"r","payment_collection_method":"{{{expectedMethod}}}"}}""",
            _maxio.Requests[^1].Body);
        Assert.Equal(299m, subscription.Price);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 6, 44, 59, TimeSpan.Zero), subscription.NextBillingDate);
    }

    [Theory]
    [InlineData("""{"errors":["One.","Two."]}""", "One. Two.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    [InlineData("<html>", "The billing system rejected the request.")]
    public async Task ReportsRejectionErrors(string body, string expected)
    {
        _maxio.Respond = _ => (HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => CreateGateway().CreateCustomerAsync("r", "a", "b", "c@example.com"));

        Assert.Equal(expected, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, 3)]
    [InlineData(HttpStatusCode.TooManyRequests, 3)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    public async Task RetriesReadsOnTransientFailuresOnly(HttpStatusCode status, int expectedRequests)
    {
        _maxio.Respond = _ => (status, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().ListSubscriptionsAsync(7));

        Assert.Equal(expectedRequests, _maxio.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, 1)]
    [InlineData(HttpStatusCode.TooManyRequests, 3)]
    public async Task RetriesWritesOnlyWhenRateLimited(HttpStatusCode status, int expectedRequests)
    {
        _maxio.Respond = _ => (status, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway().CreateCustomerAsync("r", "a", "b", "c@example.com"));

        Assert.Equal(expectedRequests, _maxio.Requests.Count);
        Assert.All(_maxio.Requests, r => Assert.Contains("\"reference\":\"r\"", r.Body));
    }

    [Fact]
    public async Task ReportsUnreadableResponsesAndConnectionFailuresAsUnavailable()
    {
        _maxio.Respond = _ => (HttpStatusCode.OK, "<html>");
        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerAsync("r"));

        _maxio.Respond = _ => throw new HttpRequestException("refused");
        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerAsync("r"));

        _maxio.Respond = _ => throw new TaskCanceledException("HttpClient.Timeout");
        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerAsync("r"));
    }

    private static string Product(int id, string handle, string archivedAt = "null")
        => $$$"""{"product":{"id":{{{id}}},"name":"P","handle":{{{handle}}},"price_in_cents":2900,"interval":1,"interval_unit":"month","archived_at":{{{archivedAt}}}}}""";

    private IBillingGateway CreateGateway(params (string Key, string? Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "key",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "family"
        };
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        var services = new ServiceCollection().AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.ConfigureAll<HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _maxio));
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private class StubHandler : HttpMessageHandler
    {
        public List<(string Url, string? Authorization, string Body)> Requests { get; } = new();
        public Func<string, (HttpStatusCode Status, string Body)> Respond { get; set; } = _ => (HttpStatusCode.OK, "{}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add((url, request.Headers.Authorization?.ToString(), body));
            var (status, responseBody) = Respond(url);
            return new HttpResponseMessage(status) { Content = new StringContent(responseBody, Encoding.UTF8, "application/json") };
        }
    }
}
