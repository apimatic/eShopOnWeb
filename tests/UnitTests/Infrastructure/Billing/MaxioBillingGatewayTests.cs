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
    private readonly StubHandler _maxio = new();
    private readonly MaxioSettings _settings = new() { ApiKey = "key", Subdomain = "acme", ProductFamilyHandle = "plans" };

    private MaxioBillingGateway Gateway() => new(
        new MaxioApiClient(new HttpClient(_maxio), Options.Create(_settings), NullLogger<MaxioApiClient>.Instance),
        Options.Create(_settings));

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndUsesBasicAuth()
    {
        _maxio.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200", request.Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("key:x")), request.Authorization);
    }

    [Theory]
    [InlineData("http://localhost:9999/maxio")]
    [InlineData("http://localhost:9999/maxio/")]
    public async Task UsesTheBaseUrlOverrideIncludingItsPath(string baseUrl)
    {
        _settings.BaseUrl = baseUrl;
        _maxio.Respond(HttpStatusCode.NotFound, "");

        await Gateway().FindCustomerAsync("a:b@c+d");

        Assert.Equal("http://localhost:9999/maxio/customers/lookup.json?reference=a%3Ab%40c%2Bd",
            Assert.Single(_maxio.Requests).Uri);
    }

    [Fact]
    public async Task MapsPlansAndSkipsArchivedOnes()
    {
        _maxio.Respond(HttpStatusCode.OK, """
            [{"product":{"name":"Pro","handle":"pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"name":"Old","handle":"old","price_in_cents":1,"interval":1,"interval_unit":"month","archived_at":"2020-01-01T00:00:00Z"}}]
            """);

        var plan = Assert.Single(await Gateway().ListPlansAsync());

        Assert.Equal(new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false), plan);
    }

    [Fact]
    public async Task SendsTheSubscriptionSchemaAndReadsTheResponse()
    {
        _maxio.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":3,"state":"active","reference":"r","product_price_in_cents":2900,"currency":"USD",
             "next_assessment_at":"2030-01-31T10:00:00+05:00","customer":{"id":7},"product":{"handle":"basic","name":"Basic"}}}
            """);

        var subscription = await Gateway().CreateSubscriptionAsync(new NewSubscription(7, "basic", "r"));

        Assert.Equal("""{"subscription":{"product_handle":"basic","customer_id":7,"reference":"r","payment_collection_method":"remittance"}}""",
            Assert.Single(_maxio.Requests).Body);
        Assert.Equal(new DateTimeOffset(2030, 1, 31, 10, 0, 0, TimeSpan.FromHours(5)), subscription.NextBillingAt);
        Assert.Equal(7, subscription.CustomerId);
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique"]}""", "Reference: must be unique")]
    [InlineData("""{"errors":{"customer":"is invalid"}}""", "customer: is invalid")]
    public async Task ReadsBothErrorShapesFromTheSpecification(string body, string expected)
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription(7, "basic", "r")));

        Assert.Equal(BillingFailure.Rejected, exception.Failure);
        Assert.Equal(expected, Assert.Single(exception.Errors));
    }

    [Fact]
    public async Task RetriesReadsAfterATransientFailure()
    {
        _maxio.Respond(HttpStatusCode.ServiceUnavailable, "").Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        Assert.Equal(2, _maxio.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesWrites()
    {
        _maxio.Respond(HttpStatusCode.ServiceUnavailable, "");

        var exception = await Assert.ThrowsAnyAsync<BillingException>(
            () => Gateway().CreateSubscriptionAsync(new NewSubscription(7, "basic", "r")));

        Assert.Equal(BillingFailure.Unavailable, exception.Failure);
        Assert.Single(_maxio.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task TreatsRefusedCredentialsAsMisconfiguration(HttpStatusCode status)
    {
        _maxio.Respond(status, "");

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListPlansAsync());

        Assert.Equal(BillingFailure.Misconfigured, exception.Failure);
    }

    [Fact]
    public async Task SendsNothingWhenNotConfigured()
    {
        _settings.ApiKey = null;

        var exception = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListPlansAsync());

        Assert.Equal(BillingFailure.NotConfigured, exception.Failure);
        Assert.Empty(_maxio.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Uri, string? Authorization, string? Body)> Requests { get; } = new();

        public StubHandler Respond(HttpStatusCode status, string body)
        {
            _responses.Enqueue((status, body));
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }
    }
}
