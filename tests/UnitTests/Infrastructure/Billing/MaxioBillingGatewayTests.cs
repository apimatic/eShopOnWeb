using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string Site = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";

    private readonly StubHandler _stub = new();

    private static MaxioOptions Options() => new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "shop-plans" };

    private MaxioBillingGateway Gateway(MaxioOptions? options = null)
    {
        options ??= Options();
        var client = new HttpClient(new MaxioRetryHandler { InnerHandler = _stub }) { BaseAddress = options.ResolveBaseAddress() };
        return new MaxioBillingGateway(client, Microsoft.Extensions.Options.Options.Create(options),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBillingGateway>.Instance);
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com/")]
    [InlineData("http://localhost:9999", "http://localhost:9999/")]
    [InlineData("https://proxy.example.com/maxio", "https://proxy.example.com/maxio/")]
    public void UsesTheBaseUrlOverrideOrDerivesOneFromTheSubdomain(string? baseUrl, string expected)
    {
        var options = Options();
        options.BaseUrl = baseUrl;

        Assert.Equal(expected, options.ResolveBaseAddress()!.ToString());
    }

    [Fact]
    public async Task ListsTheConfiguredFamilysPlansWithBasicAuth()
    {
        _stub.Reply(HttpStatusCode.OK, Site);
        _stub.Reply(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"archived_at":"2020-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await Gateway().ListPlansAsync());

        Assert.Equal(("pro", 29900L, "EUR", "month"), (plan.Handle, plan.PriceInCents, plan.Currency, plan.IntervalUnit));
        Assert.Equal("/product_families/handle:shop-plans/products.json", _stub.Requests[1].Uri.AbsolutePath);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), _stub.Requests[1].Authorization);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task SendsTheSpecsCreateSubscriptionBody(bool relationshipInvoicing, string collectionMethod)
    {
        _stub.Reply(HttpStatusCode.OK, $$$"""{"site":{"currency":"USD","relationship_invoicing_enabled":{{{(relationshipInvoicing ? "true" : "false")}}}}}""");
        _stub.Reply(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":2900,"currency":"USD",
              "current_period_ends_at":"2027-01-01T00:00:00Z","next_assessment_at":"2027-01-02T00:00:00Z",
              "product":{"handle":"basic","name":"Basic","interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await Gateway().CreateSubscriptionAsync(42, "basic", "r");

        Assert.Equal(
            $$$"""{"subscription":{"product_handle":"basic","customer_id":42,"reference":"r","payment_collection_method":"{{{collectionMethod}}}"}}""",
            _stub.Requests[1].Body);
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero), subscription.NextBillingDate);
        Assert.Equal(("basic", 2900L), (subscription.PlanHandle, subscription.PriceInCents));
    }

    [Fact]
    public async Task ReturnsNullWhenNoCustomerHasTheReference()
    {
        _stub.Reply(HttpStatusCode.NotFound, "");

        Assert.Null(await Gateway().FindCustomerIdAsync("eshop:a+b@example.com"));
        Assert.Equal("?reference=eshop%3Aa%2Bb%40example.com", _stub.Requests[0].Uri.Query);
    }

    [Theory]
    [InlineData("""{"errors":["First name: cannot be blank."]}""", "First name: cannot be blank.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReadsBothErrorShapesInTheSpec(string body, string expected)
    {
        _stub.Reply(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => Gateway().CreateCustomerAsync(new("r", "a@b.c", "a", "b")));

        Assert.Equal(expected, Assert.Single(exception.Errors));
    }

    [Fact]
    public async Task RetriesReads()
    {
        _stub.Reply(HttpStatusCode.ServiceUnavailable, "");
        _stub.Reply(HttpStatusCode.OK, """{"customer":{"id":5}}""");

        Assert.Equal(5, await Gateway().FindCustomerIdAsync("r"));
        Assert.Equal(2, _stub.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesWrites()
    {
        _stub.Reply(HttpStatusCode.ServiceUnavailable, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway().CreateCustomerAsync(new("r", "a@b.c", "a", "b")));
        Assert.Single(_stub.Requests);
    }

    [Fact]
    public async Task DoesNotCallOutWhenNotConfigured()
    {
        var options = Options();
        options.ApiKey = "";

        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => Gateway(options).FindCustomerIdAsync("r"));
        Assert.Empty(_stub.Requests);
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _replies = new();

        public List<(Uri Uri, string? Authorization, string? Body)> Requests { get; } = new();

        public void Reply(HttpStatusCode status, string body) => _replies.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            var (status, reply) = _replies.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }
}
