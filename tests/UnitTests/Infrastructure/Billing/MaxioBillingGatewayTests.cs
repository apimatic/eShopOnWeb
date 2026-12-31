using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _maxio = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "key",
        ["Maxio:Subdomain"] = "acme",
        ["Maxio:ProductFamilyHandle"] = "plans"
    };

    [Theory]
    [InlineData(null, "https://acme.chargify.com/site.json")]
    [InlineData("", "https://acme.chargify.com/site.json")]
    [InlineData("http://localhost:1234", "http://localhost:1234/site.json")]
    [InlineData("https://proxy.example.com/maxio", "https://proxy.example.com/maxio/site.json")]
    [InlineData("https://proxy.example.com/maxio/", "https://proxy.example.com/maxio/site.json")]
    public async Task UsesConfiguredBaseAddressAndCredentials(string? baseUrl, string expectedSiteUrl)
    {
        _settings["Maxio:BaseUrl"] = baseUrl;
        _maxio.Respond(HttpStatusCode.OK, "[]");
        _maxio.Respond(HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""");

        await CreateGateway().ListPlansAsync();

        Assert.EndsWith("/product_families/handle:plans/products.json?page=1&per_page=200", _maxio.Requests[0].Url);
        Assert.Equal(expectedSiteUrl, _maxio.Requests[1].Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key:x")), _maxio.Requests[0].Authorization);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Respond(HttpStatusCode.OK, """
            [{"product":{"name":"Pro","handle":"pro","price_in_cents":29950,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"name":"No handle","handle":null,"price_in_cents":100,"interval":1,"interval_unit":"month"}}]
            """);
        _maxio.Respond(HttpStatusCode.Forbidden, "");

        var plan = Assert.Single(await CreateGateway().ListPlansAsync());

        Assert.Equal("pro", plan.Handle);
        Assert.Equal(299.50m, plan.Price);
        Assert.Null(plan.Currency);
    }

    [Fact]
    public async Task CreatesInvoicedSubscriptionWithReference()
    {
        _maxio.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":5,"state":"active","reference":"ref","product_price_in_cents":29900,"currency":"USD",
             "next_assessment_at":"2027-01-31T13:57:33+05:00","product":{"handle":"pro","name":"Pro","price_in_cents":39900,"interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync("ref", 42, "pro");

        Assert.Equal("""{"subscription":{"product_handle":"pro","customer_id":42,"reference":"ref","payment_collection_method":"remittance"}}""",
            Assert.Single(_maxio.Requests).Body);
        Assert.Equal(299m, subscription.Price);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 8, 57, 33, TimeSpan.Zero), subscription.NextBillingDate);
    }

    [Fact]
    public async Task FollowsPages()
    {
        var item = """{"subscription":{"id":1,"state":"active"}}""";
        _maxio.Respond(HttpStatusCode.OK, "[" + string.Join(",", Enumerable.Repeat(item, 200)) + "]");
        _maxio.Respond(HttpStatusCode.OK, "[" + item + "]");

        Assert.Equal(201, (await CreateGateway().ListSubscriptionsAsync(1)).Count);
        Assert.Contains("page=2", _maxio.Requests[1].Url);
    }

    [Fact]
    public async Task ReturnsNoCustomerWhenReferenceIsUnknown()
    {
        _maxio.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerIdAsync("a+b@example.com"));
        Assert.EndsWith("customers/lookup.json?reference=a%2Bb%40example.com", _maxio.Requests[0].Url);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""", BillingError.ReferenceTaken)]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file for the $29.00 balance"]}""", BillingError.Rejected)]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"errors":{"customer":["can't be blank"]}}""", BillingError.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.", BillingError.Misconfigured)]
    [InlineData(HttpStatusCode.OK, "<html></html>", BillingError.Misconfigured)]
    public async Task TranslatesErrorsWithoutRetrying(HttpStatusCode statusCode, string body, BillingError expected)
    {
        _maxio.Respond(statusCode, body);

        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().CreateSubscriptionAsync("ref", 1, "pro"));

        Assert.Equal(expected, exception.Error);
        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task RetriesTransientFailures()
    {
        _maxio.Respond(HttpStatusCode.TooManyRequests, "");
        _maxio.Fail(new HttpRequestException("connection reset"));
        _maxio.Respond(HttpStatusCode.Created, """{"customer":{"id":9}}""");

        Assert.Equal(9, await CreateGateway().CreateCustomerAsync("ref", new("a@example.com", "a@example.com")));
        Assert.Equal(3, _maxio.Requests.Count);
        Assert.All(_maxio.Requests, r => Assert.Contains("\"reference\":\"ref\"", r.Body));
    }

    [Fact]
    public async Task GivesUpAfterRepeatedFailures()
    {
        for (var i = 0; i < 3; i++) _maxio.Fail(new HttpRequestException("connection refused"));

        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().FindCustomerIdAsync("ref"));

        Assert.Equal(BillingError.Unavailable, exception.Error);
        Assert.Equal(3, _maxio.Requests.Count);
    }

    [Theory]
    [InlineData("Maxio:ApiKey", "")]
    [InlineData("Maxio:ProductFamilyHandle", null)]
    [InlineData("Maxio:Subdomain", "")]
    [InlineData("Maxio:Subdomain", "evil.example.com/")]
    [InlineData("Maxio:BaseUrl", "not-a-url")]
    public void ReportsUnusableSettings(string key, string? value)
    {
        _settings[key] = value;

        var exception = Assert.Throws<BillingException>(() => CreateGateway());

        Assert.Equal(BillingError.NotConfigured, exception.Error);
    }

    private IBillingGateway CreateGateway()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(_settings).Build());
        services.AddHttpClient(MaxioServiceCollectionExtensions.HTTP_CLIENT_NAME).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private record RecordedRequest(string Url, string? Authorization, string Body);

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public List<RecordedRequest> Requests { get; } = new();

        public void Respond(HttpStatusCode statusCode, string body)
            => _responses.Enqueue(() => new HttpResponseMessage(statusCode) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        public void Fail(Exception exception) => _responses.Enqueue(() => throw exception);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            return _responses.Dequeue()();
        }
    }
}
