using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _handler = new();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-key",
        Subdomain = "acme",
        ProductFamilyHandle = "plans"
    };

    private MaxioBillingGateway CreateGateway() => new(
        new HttpClient(_handler),
        Options.Create(_options),
        new MaxioSiteCache(),
        NullLogger<MaxioBillingGateway>.Instance);

    private const string Site = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";

    private static string Subscription(string state = "active") => $$"""
        {"subscription":{"id":5,"state":"{{state}}","reference":"r","currency":"USD","product_price_in_cents":29900,
          "next_assessment_at":"2027-01-31T17:15:40+05:00","created_at":"2026-12-31T17:15:40+05:00",
          "cancel_at_end_of_period":false,"customer":{"id":7},
          "product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"} } }
        """;

    [Fact]
    public async Task DerivesAddressFromSubdomainAndAuthenticatesWithApiKey()
    {
        _handler.Respond(HttpStatusCode.NotFound, "");

        await CreateGateway().FindCustomerByReferenceAsync("a+b@example.com", default);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%40example.com",
            request.Uri.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999/mock")]
    [InlineData("http://localhost:9999/mock/")]
    public async Task UsesBaseUrlOverrideIncludingItsPath(string baseUrl)
    {
        _options.BaseUrl = baseUrl;
        _options.Subdomain = null;
        _handler.Respond(HttpStatusCode.NotFound, "");

        await CreateGateway().FindCustomerByReferenceAsync("u", default);

        Assert.Equal("http://localhost:9999/mock/customers/lookup.json?reference=u",
            Assert.Single(_handler.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamilyWithoutArchivedOnes()
    {
        _handler.Respond(HttpStatusCode.OK, Site);
        _handler.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month",
                         "require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month",
                         "require_credit_card":false,"archived_at":"2020-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await CreateGateway().ListPlansAsync(default));

        Assert.Equal(("pro", 29900L, "EUR"), (plan.Handle, plan.PriceInCents, plan.Currency));
        Assert.Contains("/product_families/handle:plans/products.json", _handler.Requests[1].Uri.AbsoluteUri);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesSubscriptionWithInvoiceCollectionSuitedToTheSite(bool relationshipInvoicing,
        string expectedMethod)
    {
        _handler.Respond(HttpStatusCode.OK,
            $$"""{"site":{"currency":"USD","relationship_invoicing_enabled":{{(relationshipInvoicing ? "true" : "false")}} } }""");
        _handler.Respond(HttpStatusCode.Created, Subscription());

        var created = await CreateGateway().CreateSubscriptionAsync(7, "pro", "u:pro:1", default);

        Assert.Equal(29900, created.PriceInCents);
        Assert.NotNull(created.NextBillingAt);
        using var body = JsonDocument.Parse(_handler.Requests[1].Body!);
        var subscription = body.RootElement.GetProperty("subscription");
        Assert.Equal("pro", subscription.GetProperty("product_handle").GetString());
        Assert.Equal(7, subscription.GetProperty("customer_id").GetInt64());
        Assert.Equal("u:pro:1", subscription.GetProperty("reference").GetString());
        Assert.Equal(expectedMethod, subscription.GetProperty("payment_collection_method").GetString());
        Assert.True(Guid.TryParse(body.RootElement.GetProperty("uniqueness_token").GetString(), out _));
    }

    [Fact]
    public async Task ReportsNoNextBillingDateForEndedSubscription()
    {
        _handler.Respond(HttpStatusCode.OK, Subscription("canceled"));

        var subscription = await CreateGateway().FindSubscriptionByReferenceAsync("r", default);

        Assert.Null(subscription!.NextBillingAt);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique - that value has been taken."]}""", true)]
    [InlineData("""{"errors":["No payment method was on file"]}""", false)]
    [InlineData("""{"errors":{"customer":"is invalid"}}""", false)]
    public async Task TreatsUnprocessableAsRefusal(string response, bool duplicate)
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, response);

        var ex = await Assert.ThrowsAsync<BillingRejectedException>(() => CreateCustomer());

        Assert.Equal(duplicate, ex.IsDuplicateReference);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task SendsAFailedWriteOnlyOnce(HttpStatusCode status)
    {
        _handler.Respond(status, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateCustomer());

        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task RetriesAReadThroughABriefOutage()
    {
        _handler.Respond(HttpStatusCode.ServiceUnavailable, "");
        _handler.Respond(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"u"}}""");

        var customer = await CreateGateway().FindCustomerByReferenceAsync("u", default);

        Assert.Equal(7, customer!.Id);
    }

    [Fact]
    public async Task BacksOffWhenRateLimited()
    {
        _handler.Respond(HttpStatusCode.TooManyRequests, "");

        var ex = await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway().FindCustomerByReferenceAsync("u", default));

        Assert.NotNull(ex.RetryAfter);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task TreatsRejectedCredentialsAsConfigurationError()
    {
        _handler.Respond(HttpStatusCode.Unauthorized, "");

        await Assert.ThrowsAsync<BillingConfigurationException>(() => CreateCustomer());
    }

    [Fact]
    public async Task MakesNoCallWhenSettingsAreMissing()
    {
        _options.ApiKey = "";

        var ex = await Assert.ThrowsAsync<BillingConfigurationException>(() => CreateCustomer());

        Assert.Contains("Maxio:ApiKey", ex.Message);
        Assert.Empty(_handler.Requests);
    }

    private Task<BillingCustomer> CreateCustomer() => CreateGateway()
        .CreateCustomerAsync(Subscriber.ForUser("u@example.com", null), default);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(Uri Uri, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString(), body));

            var (status, content) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }
    }
}
