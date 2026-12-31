using System.Net;
using System.Text;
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
    private readonly MaxioOptions _options = new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "family" };

    private MaxioBillingGateway Gateway() => new(
        new HttpClient(new MaxioRetryHandler(TimeSpan.Zero) { InnerHandler = _handler }),
        Options.Create(_options), NullLogger<MaxioBillingGateway>.Instance);

    [Fact]
    public async Task ListsPlansFromTheConfiguredFamilyUsingBasicAuth()
    {
        _handler.Respond(HttpStatusCode.OK, """
            [{"product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},
             {"product":{"id":2,"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month","archived_at":"2020-01-01T00:00:00Z"}}]
            """);

        var plans = await Gateway().ListPlansAsync(default);

        var plan = Assert.Single(plans);
        Assert.Equal(29900, plan.PriceInCents);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999")]
    [InlineData("http://localhost:9999/")]
    public async Task BaseUrlOverridesTheSubdomain(string baseUrl)
    {
        _options.BaseUrl = baseUrl;
        _options.Subdomain = null;
        _handler.Respond(HttpStatusCode.NotFound, "");

        await Gateway().FindCustomerAsync("a+b@example.com", default);

        Assert.Equal("http://localhost:9999/customers/lookup.json?reference=a%2Bb%40example.com", _handler.Requests[0].Url);
    }

    [Fact]
    public async Task KeepsAPathInTheBaseUrl()
    {
        _options.BaseUrl = "http://localhost:9999/maxio";
        _handler.Respond(HttpStatusCode.NotFound, "");

        await Gateway().FindSubscriptionAsync("r", default);

        Assert.Equal("http://localhost:9999/maxio/subscriptions/lookup.json?reference=r", _handler.Requests[0].Url);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task BillsCardFreePlansByTheSitesInvoiceMethod(bool relationshipInvoicing, string expected)
    {
        _handler.Respond(HttpStatusCode.OK, $$$"""{"site":{"relationship_invoicing_enabled":{{{(relationshipInvoicing ? "true" : "false")}}}}}""");
        _handler.Respond(HttpStatusCode.Created, """{"subscription":{"id":5,"state":"active","product_price_in_cents":2900,"next_assessment_at":"2027-02-01T00:00:00+05:00","product":{"handle":"basic","name":"Basic"}}}""");

        var subscription = await Gateway().CreateSubscriptionAsync(7, Plan(requiresPaymentMethod: false), "ref", default);

        Assert.Equal($$$"""{"subscription":{"product_handle":"basic","customer_id":7,"reference":"ref","payment_collection_method":"{{{expected}}}"}}""",
            _handler.Requests[1].Body);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.FromHours(5)), subscription.NextBillingDate);
    }

    [Fact]
    public async Task LeavesTheCollectionMethodToMaxioWhenThePlanNeedsACard()
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Payment profile: cannot be blank."]}""");

        var exception = await Assert.ThrowsAsync<BillingException>(
            () => Gateway().CreateSubscriptionAsync(7, Plan(requiresPaymentMethod: true), "ref", default));

        Assert.Equal(BillingErrorKind.Rejected, exception.Kind);
        Assert.Equal("Payment profile: cannot be blank.", Assert.Single(exception.Errors));
        Assert.DoesNotContain("payment_collection_method", Assert.Single(_handler.Requests).Body);
    }

    [Fact]
    public async Task RetriesTransientReadFailures()
    {
        _handler.Respond(HttpStatusCode.ServiceUnavailable, "");
        _handler.Respond(HttpStatusCode.TooManyRequests, "");
        _handler.Respond(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"r"}}""");

        var customer = await Gateway().FindCustomerAsync("r", default);

        Assert.Equal(7, customer!.Id);
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task NeverReplaysAWrite()
    {
        _handler.Respond(HttpStatusCode.InternalServerError, "");

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway().CreateCustomerAsync(
            new Subscriber("r", "r@example.com", "r", "eShopOnWeb"), default));

        Assert.Equal(BillingErrorKind.Unavailable, exception.Kind);
        Assert.Single(_handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingErrorKind.Misconfigured)]
    [InlineData(HttpStatusCode.NotFound, BillingErrorKind.Misconfigured)]
    [InlineData(HttpStatusCode.BadGateway, BillingErrorKind.Unavailable)]
    public async Task ClassifiesFailedWrites(HttpStatusCode status, BillingErrorKind kind)
    {
        _handler.Respond(status, "");

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway().CreateCustomerAsync(
            new Subscriber("r", "r@example.com", "r", "eShopOnWeb"), default));

        Assert.Equal(kind, exception.Kind);
    }

    [Fact]
    public async Task ReportsMissingSettingsWithoutCallingMaxio()
    {
        _options.ApiKey = null;

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListPlansAsync(default));

        Assert.Equal(BillingErrorKind.Misconfigured, exception.Kind);
        Assert.Contains("Maxio:ApiKey", exception.Message);
        Assert.Empty(_handler.Requests);
    }

    private static SubscriptionPlan Plan(bool requiresPaymentMethod) =>
        new("basic", "Basic", null, 2900, 1, "month", requiresPaymentMethod);

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            var (status, content) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }
}
