using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Checks what goes over the wire against the shapes in maxio-spec/.
/// </summary>
public class MaxioBillingGatewayTests
{
    private readonly StubHandler _handler = new();
    private readonly MaxioSettings _settings = new()
    {
        ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "family"
    };

    [Fact]
    public async Task ListsPlansFromTheConfiguredFamilyUsingBasicAuth()
    {
        _handler.Respond("""{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""");
        _handler.Respond("""
            [{"product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},
             {"product":{"id":2,"handle":"old","name":"Old","price_in_cents":1,"archived_at":"2020-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await Gateway().ListPlansAsync());

        Assert.Equal(new SubscriptionPlan("pro", "Pro", null, 29900, "EUR", 1, "month", false), plan);
        var request = _handler.Requests[1];
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Authorization);
    }

    [Fact]
    public async Task UsesBaseUrlVerbatimWhenSet()
    {
        _settings.BaseUrl = "http://localhost:9999/maxio/";
        _handler.Respond("""{"customer":{"id":5,"reference":"a b"}}""");

        await Gateway().FindCustomerAsync("a b");

        Assert.Equal("http://localhost:9999/maxio/customers/lookup.json?reference=a%20b", _handler.Requests[0].Url);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task BillsCardlessPlansByInvoiceUsingTheSitesTerm(bool relationshipInvoicing, string expected)
    {
        _handler.Respond($$$"""{"site":{"currency":"USD","relationship_invoicing_enabled":{{{(relationshipInvoicing ? "true" : "false")}}}}}""");
        _handler.Respond("""{"subscription":{"id":11,"state":"active","product_price_in_cents":29900,"customer":{"id":5},"product":{"id":1,"handle":"pro"}}}""",
            HttpStatusCode.Created);

        var subscription = await Gateway().CreateSubscriptionAsync(5, Plan(requiresPaymentMethod: false), "ref-1");

        Assert.Equal("pro", subscription.PlanHandle);
        Assert.Equal(
            $$$"""{"subscription":{"product_handle":"pro","customer_id":5,"reference":"ref-1","payment_collection_method":"{{{expected}}}"}}""",
            _handler.Requests[1].Body);
    }

    [Fact]
    public async Task LeavesCollectionMethodToTheSiteForPlansThatNeedACard()
    {
        _handler.Respond("""{"subscription":{"id":11,"state":"active"}}""", HttpStatusCode.Created);

        await Gateway().CreateSubscriptionAsync(5, Plan(requiresPaymentMethod: true), "ref-1");

        Assert.DoesNotContain("payment_collection_method", _handler.Requests.Single().Body);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique."]}""", "Reference: must be unique.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "can't be blank")]
    public async Task ReportsValidationErrorsInEitherShape(string body, string expected)
    {
        _handler.Respond(body, HttpStatusCode.UnprocessableEntity);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() =>
            Gateway().CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "a@example.com")));

        Assert.Equal(expected, Assert.Single(exception.Errors));
    }

    [Fact]
    public async Task TreatsMissingCustomerAsNull()
    {
        _handler.Respond("", HttpStatusCode.NotFound);

        Assert.Null(await Gateway().FindCustomerAsync("nobody"));
    }

    [Fact]
    public async Task RetriesReads()
    {
        _handler.Respond("", HttpStatusCode.ServiceUnavailable);
        _handler.Respond("""{"customer":{"id":5}}""");

        Assert.Equal(5, (await Gateway().FindCustomerAsync("r"))!.Id);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesWrites()
    {
        _handler.Respond("", HttpStatusCode.ServiceUnavailable);

        await Assert.ThrowsAsync<BillingUnavailableException>(() =>
            Gateway().CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "a@example.com")));
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task ReportsRefusedApiKeyAsConfigurationProblem()
    {
        _handler.Respond("", HttpStatusCode.Unauthorized);

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().FindCustomerAsync("r"));
    }

    [Theory]
    [InlineData(null, "acme")]
    [InlineData("key", null)]
    [InlineData("key", "evil.example.com/")]
    public async Task SendsNothingWhenSettingsAreUnusable(string? apiKey, string? subdomain)
    {
        _settings.ApiKey = apiKey;
        _settings.Subdomain = subdomain;

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().FindCustomerAsync("r"));
        Assert.Empty(_handler.Requests);
    }

    private static SubscriptionPlan Plan(bool requiresPaymentMethod) =>
        new("pro", "Pro", null, 29900, "USD", 1, "month", requiresPaymentMethod);

    private MaxioBillingGateway Gateway()
    {
        var options = Options.Create(_settings);
        var client = new MaxioApiClient(new HttpClient(_handler), options, NullLogger<MaxioApiClient>.Instance);
        return new MaxioBillingGateway(client, options, new MemoryCache(new MemoryCacheOptions()));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Url, string? Authorization, string Body)> Requests { get; } = new();

        public void Respond(string body, HttpStatusCode status = HttpStatusCode.OK) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
