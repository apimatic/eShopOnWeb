using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private const string SITE = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";

    private readonly StubHandler _maxio = new();

    private MaxioBillingGateway Gateway(MaxioSettings? settings = null)
    {
        settings ??= new MaxioSettings { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "plans" };
        var resilience = new MaxioResilienceHandler(TimeSpan.Zero) { InnerHandler = _maxio };
        return new MaxioBillingGateway(new HttpClient(resilience), Options.Create(settings),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBillingGateway>.Instance);
    }

    [Theory]
    [InlineData("acme", null, "https://acme.chargify.com/")]
    [InlineData("acme", "http://localhost:9/maxio", "http://localhost:9/maxio/")]
    [InlineData(null, "https://acme.ebilling.maxio.com/", "https://acme.ebilling.maxio.com/")]
    public void DerivesTheBaseAddressUnlessOneIsConfigured(string? subdomain, string? baseUrl, string expected)
    {
        var settings = new MaxioSettings { Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.Equal(expected, settings.GetBaseAddress()!.ToString());
    }

    [Fact]
    public async Task ListsTheUnarchivedPlansOfTheConfiguredFamily()
    {
        _maxio.Reply(HttpStatusCode.OK, SITE);
        _maxio.Reply(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"archived_at":"2020-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await Gateway().ListPlansAsync());

        Assert.Equal(("pro", 29900L, "EUR", "month"), (plan.Handle, plan.PriceInCents, plan.Currency, plan.IntervalUnit));
        var request = _maxio.Requests[1];
        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesAnInvoicedSubscriptionWithADeduplicationToken(bool relationshipInvoicing, string method)
    {
        _maxio.Reply(HttpStatusCode.OK,
            $$$"""{"site":{"currency":"USD","relationship_invoicing_enabled":{{{(relationshipInvoicing ? "true" : "false")}}}}}""");
        _maxio.Reply(HttpStatusCode.Created, """
            {"subscription":{"id":95961096,"state":"active","product_price_in_cents":29900,"currency":"USD",
              "next_assessment_at":"2027-02-01T01:00:38+05:00","product":{"handle":"pro","name":"Pro Plan","interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await Gateway().CreateSubscriptionAsync(7, "pro", "token-1");

        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 1, 0, 38, TimeSpan.FromHours(5)), subscription.NextBillingAt);
        var body = JsonDocument.Parse(_maxio.Requests[1].Body!).RootElement;
        Assert.Equal("token-1", body.GetProperty("uniqueness_token").GetString());
        var sent = body.GetProperty("subscription");
        Assert.Equal("pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal(7, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal(method, sent.GetProperty("payment_collection_method").GetString());
    }

    [Fact]
    public async Task ReturnsNoCustomerWhenTheReferenceIsUnknown()
    {
        _maxio.Reply(HttpStatusCode.NotFound, "");

        Assert.Null(await Gateway().FindCustomerAsync("a+b@example.com"));
        Assert.EndsWith("customers/lookup.json?reference=a%2Bb%40example.com", _maxio.Requests[0].Url);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique"]}""", BillingError.Rejected, "Reference: must be unique")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"errors":{"customer":"is invalid"}}""", BillingError.Rejected, "customer: is invalid")]
    [InlineData(HttpStatusCode.Conflict, """{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""", BillingError.Conflict, "already")]
    [InlineData(HttpStatusCode.Unauthorized, "", BillingError.Misconfigured, "not available")]
    [InlineData(HttpStatusCode.InternalServerError, "<html>", BillingError.Unavailable, "failed")]
    public async Task TranslatesErrorsAndNeverRetriesWrites(HttpStatusCode status, string body, BillingError expected, string message)
    {
        _maxio.Reply(status, body);

        var ex = await Assert.ThrowsAsync<BillingException>(() =>
            Gateway().CreateCustomerAsync(new Subscriber("ref", "a@b.com", "A", "B")));

        Assert.Equal(expected, ex.Error);
        Assert.Contains(message, ex.Message);
        Assert.Single(_maxio.Requests);
    }

    [Fact]
    public async Task RetriesThrottledReads()
    {
        _maxio.Reply(HttpStatusCode.TooManyRequests, "");
        _maxio.Reply(HttpStatusCode.OK, """{"customer":{"id":5,"reference":"ref"}}""");

        Assert.Equal(5, (await Gateway().FindCustomerAsync("ref"))!.Id);
        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Fact]
    public async Task FailsAsMisconfiguredWithoutCallingOutWhenSettingsAreMissing()
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => Gateway(new MaxioSettings()).ListPlansAsync());

        Assert.Equal(BillingError.Misconfigured, ex.Error);
        Assert.Empty(_maxio.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _replies = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Reply(HttpStatusCode status, string body) => _replies.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            var reply = _replies.Dequeue();
            return new HttpResponseMessage(reply.Status)
            {
                Content = new StringContent(reply.Body, Encoding.UTF8, "application/json")
            };
        }
    }
}
