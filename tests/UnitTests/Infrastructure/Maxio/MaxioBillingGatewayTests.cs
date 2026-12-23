using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _http = new();

    private IBillingGateway CreateGateway(params (string Key, string? Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "plans"
        };
        foreach (var (key, value) in overrides) settings[key] = value;

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptionBilling(configuration);
        services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _http);

        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticatesWithTheKey()
    {
        _http.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway().ListPlansAsync();

        var request = Assert.Single(_http.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200", request.Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999/api/v1/billing")]
    [InlineData("http://localhost:9999/api/v1/billing/")]
    public async Task UsesTheBaseUrlOverrideIncludingItsPath(string baseUrl)
    {
        _http.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway(("Maxio:BaseUrl", baseUrl), ("Maxio:Subdomain", null)).ListSubscriptionsAsync(7);

        Assert.Equal("http://localhost:9999/api/v1/billing/customers/7/subscriptions.json", Assert.Single(_http.Requests).Uri);
    }

    [Fact]
    public async Task ReadsPlansAndSkipsArchivedOnes()
    {
        _http.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month","archived_at":"2020-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await CreateGateway().ListPlansAsync());

        Assert.Equal(("pro", 29900L, "month"), (plan.Handle, plan.PriceInCents, plan.IntervalUnit));
    }

    [Fact]
    public async Task SendsAnInvoicedSubscriptionWithReferenceAndUniquenessToken()
    {
        _http.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":5,"state":"active","product_price_in_cents":2900,"currency":"USD",
             "next_assessment_at":"2027-01-23T14:26:15+05:00","product":{"handle":"basic","name":"Basic","interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(42, "basic", "a@b.c:basic:0");

        Assert.Equal(DateTimeOffset.Parse("2027-01-23T14:26:15+05:00"), subscription.NextBillingAt);
        using var body = JsonDocument.Parse(Assert.Single(_http.Requests).Body!);
        var sent = body.RootElement.GetProperty("subscription");
        Assert.Equal("basic", sent.GetProperty("product_handle").GetString());
        Assert.Equal(42, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("a@b.c:basic:0", sent.GetProperty("reference").GetString());
        Assert.Equal("remittance", sent.GetProperty("payment_collection_method").GetString());
        Assert.False(string.IsNullOrEmpty(body.RootElement.GetProperty("uniqueness_token").GetString()));
    }

    [Fact]
    public async Task TreatsAnUnknownCustomerReferenceAsNoCustomer()
    {
        _http.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerByReferenceAsync("a+b@example.com"));
        Assert.EndsWith("customers/lookup.json?reference=a%2Bb%40example.com", Assert.Single(_http.Requests).Uri);
    }

    [Theory]
    [InlineData("""{"errors":["First name: cannot be blank."]}""", "First name: cannot be blank.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReportsBothShapesOfValidationError(string body, string expected)
    {
        _http.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => CreateGateway().CreateSubscriptionAsync(1, "pro", "r"));

        Assert.Equal(expected, exception.Message);
    }

    [Fact]
    public async Task RetriesAReadThatFailsTransiently()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable, "");
        _http.Respond(HttpStatusCode.OK, "[]");

        Assert.Empty(await CreateGateway().ListSubscriptionsAsync(1));
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task NeverResendsAWrite()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().CreateSubscriptionAsync(1, "pro", "r"));
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task DoesNotRetryWhenRateLimited()
    {
        _http.Respond(HttpStatusCode.TooManyRequests, "");

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().ListPlansAsync());

        Assert.NotNull(exception.RetryAfter);
        Assert.Single(_http.Requests);
    }

    [Theory]
    [InlineData("Maxio:ApiKey", null)]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:Subdomain", null)]
    [InlineData("Maxio:Subdomain", "evil.example/path?")]
    public async Task SendsNothingWhenNotConfigured(string key, string? value)
    {
        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => CreateGateway((key, value)).ListPlansAsync());
        Assert.Empty(_http.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Uri, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sent = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), sent));

            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
